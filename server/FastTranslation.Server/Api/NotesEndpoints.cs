using System.Security.Claims;
using System.Text.Json;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.AspNetCore.Mvc;

namespace FastTranslation.Server.Api;

/// <summary>
/// 单词本：保存下来的每个单词 / 短语 / 句子。三个书架其实是同一张表按
/// <c>kind</c> 过滤，所以在书架之间移动条目是一次 PATCH，而不是在表之间搬迁。
/// </summary>
public static class NotesEndpoints
{
    public static void MapNotesEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notes").WithTags("notes").RequireAuthorization();

        group.MapPost("/", Save);
        group.MapGet("/", List);
        group.MapPatch("/{id:guid}", Update);
        group.MapDelete("/{id:guid}", Delete);
        group.MapGet("/review", ReviewQueue);
        group.MapPost("/{id:guid}/review", Grade);
    }

    private const int DefaultNewLimit = 20;
    private const int DefaultQueueLimit = 50;
    private const int MaxDictionaryChars = 8192;

    private static IResult Save(
        [FromBody] SaveNoteRequest request,
        ClaimsPrincipal principal,
        NoteStore store,
        AccountStore accounts,
        ServerDatabase database)
    {
        var userId = principal.GetUserId();

        // 保存是付费墙（设计 §5 阶段二 / D8）。故意在幂等查询之前检查：
        // 免费账号连“已存在相同条目”这件事都不该得知。
        if (CheckNotebookAccess(userId, accounts, database) is { } denied) return denied;

        var source = (request.SourceText ?? string.Empty).Trim();
        if (source.Length == 0)
        {
            return Results.BadRequest(new ErrorResponse("source_text_required"));
        }

        var kind = NoteKinds.TryParse(request.Kind, out var parsed)
            ? parsed
            : NoteClassifier.Classify(source);

        var dictionaryJson = ReadDictionarySnapshot(request.Dictionary);

        // 双击「保存」会重复提交；已有词条不占新名额，所以先查重再检查上限。
        if (store.FindLive(userId, kind, source) is { } existing)
        {
            var saved = BackfillDictionary(store, userId, existing, dictionaryJson);
            return Results.Ok(ToDto(saved));
        }

        if (store.CountLive(userId) >= NoteStore.MaxNotesPerAccount)
        {
            return Results.Json(new ErrorResponse("notes_limit_reached"), statusCode: StatusCodes.Status409Conflict);
        }

        var created = store.Create(
            userId,
            kind,
            source,
            (request.TargetText ?? string.Empty).Trim(),
            LanguageOrAuto(request.SourceLang),
            LanguageOrAuto(request.TargetLang),
            request.Model ?? string.Empty,
            request.OriginApp ?? string.Empty,
            dictionaryJson);

        return Results.Ok(ToDto(created));
    }

    private static string LanguageOrAuto(string? language) => string.IsNullOrWhiteSpace(language) ? "auto" : language;

    private static string ReadDictionarySnapshot(JsonElement? value)
    {
        // 词典快照只透传对象。超限时丢弃快照而非截断 JSON，词条本身仍可保存。
        if (value is not { ValueKind: JsonValueKind.Object } dictionary) return string.Empty;
        var json = dictionary.GetRawText();
        return json.Length <= MaxDictionaryChars ? json : string.Empty;
    }

    private static NoteRecord BackfillDictionary(NoteStore store, Guid userId, NoteRecord existing, string dictionaryJson)
    {
        // v105：老词条没有词性信息，重新保存只补缺失的快照，不覆盖已有词典或译文。
        if (existing.DictionaryJson.Length > 0 || dictionaryJson.Length == 0) return existing;
        return store.SetDictionary(userId, existing.Id, dictionaryJson) ?? existing;
    }

    private static IResult List(
        [FromQuery] string? kind,
        [FromQuery(Name = "q")] string? query,
        [FromQuery] int? limit,
        [FromQuery] int? offset,
        ClaimsPrincipal principal,
        NoteStore store)
    {
        if (!TryReadShelf(kind, out var shelf))
        {
            return Results.BadRequest(new ErrorResponse("kind_invalid"));
        }

        var take = Math.Clamp(limit ?? 100, 1, 500);
        var skip = Math.Max(0, offset ?? 0);
        var items = store.List(principal.GetUserId(), shelf, query, take, skip).Select(ToDto).ToList();
        return Results.Ok(new NotePageResponse(items, store.CountLive(principal.GetUserId(), shelf, query), take, skip));
    }

    private static IResult Update(
        Guid id,
        [FromBody] UpdateNoteRequest request,
        ClaimsPrincipal principal,
        NoteStore store)
    {
        if (!TryReadShelf(request.Kind, out var shelf))
        {
            return Results.BadRequest(new ErrorResponse("kind_invalid"));
        }

        var updated = store.Update(principal.GetUserId(), id, shelf, request.Note);
        return updated is null
            ? Results.NotFound(new ErrorResponse("note_missing"))
            : Results.Ok(ToDto(updated));
    }

    private static IResult Delete(Guid id, ClaimsPrincipal principal, NoteStore store) =>
        store.SoftDelete(principal.GetUserId(), id)
            ? Results.Ok(new MessageResponse("note_deleted"))
            : Results.NotFound(new ErrorResponse("note_missing"));

    /// <summary>
    /// 今天的队列。<paramref name="dayStart"/> 是调用方本地时间零点对应的 Unix 秒——
    /// 服务端从不猜测时区（设计 §5.4）。
    /// </summary>
    private static IResult ReviewQueue(
        [FromQuery] long? dayStart,
        [FromQuery] int? newLimit,
        [FromQuery] int? limit,
        ClaimsPrincipal principal,
        NoteStore store,
        AccountStore accounts,
        ServerDatabase database)
    {
        var userId = principal.GetUserId();
        if (CheckNotebookAccess(userId, accounts, database) is { } denied)
        {
            return denied;
        }

        var start = dayStart is > 0 ? dayStart.Value : StartOfTodayUtc(database.NowUnix);
        var wantedNew = Math.Clamp(newLimit ?? DefaultNewLimit, 0, 100);
        var take = Math.Clamp(limit ?? DefaultQueueLimit, 1, 200);

        var due = store.ListDue(userId, database.NowUnix, take);
        // v101: 配额按「今天第一次评分」算，列表则包含所有未学的新卡（不按创建日期过滤）。
        // 旧实现两者都按 created_at >= dayStart，跨天没学完的新卡会永久消失。
        var introduced = store.CountIntroducedSince(userId, start);
        var quota = Math.Max(0, wantedNew - introduced);
        IReadOnlyList<NoteRecord> fresh = quota == 0 ? [] : store.ListFresh(userId, quota);

        return Results.Ok(new ReviewQueueResponse(
            due.Select(ToDto).ToList(),
            fresh.Select(ToDto).ToList(),
            due.Count,
            quota,
            take,
            wantedNew));
    }

    private static IResult Grade(
        Guid id,
        [FromBody] GradeNoteRequest request,
        ClaimsPrincipal principal,
        NoteStore store,
        AccountStore accounts,
        ServerDatabase database)
    {
        var userId = principal.GetUserId();
        if (CheckNotebookAccess(userId, accounts, database) is { } denied)
        {
            return denied;
        }

        if (!ReviewSchedule.TryParseGrade(request.Grade, out var grade))
        {
            return Results.BadRequest(new ErrorResponse("grade_invalid"));
        }

        var existing = store.FindById(userId, id);
        if (existing is null)
        {
            return Results.NotFound(new ErrorResponse("note_missing"));
        }

        var now = database.NowUnix;
        var (stage, dueAt) = ReviewSchedule.Schedule(existing.Stage, grade, now);
        var updated = store.SetReview(userId, id, stage, dueAt, ReviewSchedule.ToWire(grade), now);
        return updated is null
            ? Results.NotFound(new ErrorResponse("note_missing"))
            : Results.Ok(ToDto(updated));
    }

    // 只在保存和复习前检查；原有条目的查询、修改和删除不随订阅到期而失效。
    private static IResult? CheckNotebookAccess(Guid userId, AccountStore accounts, ServerDatabase database)
    {
        var user = accounts.FindUserById(userId);
        if (user is null || user.Disabled)
        {
            return Results.Json(new ErrorResponse("account_disabled"), statusCode: StatusCodes.Status403Forbidden);
        }

        if (!Entitlement.AllowsNotebook(user.Plan, user.PlanExpiresAt, database.NowUnix))
        {
            return Results.Json(new ErrorResponse("subscription_required"), statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }

    // 列表和修改允许省略书架，传错则拒绝；只有保存可以按原文推断，不能共用这条回退。
    private static bool TryReadShelf(string? kind, out NoteKind? shelf)
    {
        shelf = null;
        if (string.IsNullOrWhiteSpace(kind)) return true;
        if (!NoteKinds.TryParse(kind, out var parsed)) return false;
        shelf = parsed;
        return true;
    }

    /// <summary>客户端省略 dayStart 时的兜底：UTC 零点。客户端总会送自己的本地零点。</summary>
    private static long StartOfTodayUtc(long nowUnix) => nowUnix - (nowUnix % 86_400L);

    private static NoteDto ToDto(NoteRecord note) => new(
        note.Id,
        NoteKinds.ToWire(note.Kind),
        note.SourceText,
        note.TargetText,
        note.SourceLang,
        note.TargetLang,
        note.Model,
        note.OriginApp,
        note.Note,
        note.CreatedAt,
        note.UpdatedAt,
        note.Stage,
        note.DueAt,
        note.LastGrade,
        note.ReviewCount,
        note.Lapses,
        note.ReviewedAt,
        ParseDictionary(note.DictionaryJson));

    /// <summary>旧行或手工改坏的行按「没有词典」处理，词条本身照常返回。</summary>
    private static JsonElement? ParseDictionary(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
