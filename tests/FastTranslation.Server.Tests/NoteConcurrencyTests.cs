using System.Net;
using System.Net.Http.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class NoteConcurrencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_serializes_duplicate_and_last_slot_requests(bool lastSlot)
    {
        using var factory = new ServerFactory();
        using var client = await factory.SignedInNotesClientAsync();
        var database = factory.Services.GetRequiredService<ServerDatabase>();
        using var connection = database.Open();
        if (lastSlot)
        {
            using var seed = connection.CreateCommand();
            seed.CommandText = """
                WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i < $rows)
                INSERT INTO notes(id,user_id,kind,source_text,target_text,source_lang,target_lang,
                                  model,origin_app,note,created_at,updated_at)
                SELECT printf('00000000-0000-0000-0000-%012d',i),users.id,'word','seed'||i,
                       '译','en','zh','','','',1,1 FROM seq CROSS JOIN users
                """;
            seed.Parameters.AddWithValue("$rows", NoteStore.MaxNotesPerAccount - 1);
            Assert.Equal(NoteStore.MaxNotesPerAccount - 1, seed.ExecuteNonQuery());
        }

        // 先占住写事务，让两个请求同时到达写入点。断言只看响应和最终数据，不依赖锁等待时长。
        using var blocker = connection.BeginTransaction(deferred: false);
        var first = client.SaveNoteAsync(NotesTestHelpers.Pair("race", "甲"));
        var second = client.SaveNoteAsync(NotesTestHelpers.Pair(lastSlot ? "other" : "race", "乙"));
        await Task.Delay(200);
        blocker.Commit();
        var responses = await Task.WhenAll(first, second);
        if (lastSlot)
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
            Assert.Single(responses, r => r.IsSuccessStatusCode);
        }
        else
        {
            Assert.All(responses, r => r.EnsureSuccessStatusCode());
            var a = await responses[0].Content.ReadFromJsonAsync<NoteDto>();
            var b = await responses[1].Content.ReadFromJsonAsync<NoteDto>();
            Assert.Equal(a!.Id, b!.Id);
        }
        var page = await client.GetFromJsonAsync<NotePageResponse>("/api/v1/notes/?limit=1");
        Assert.Equal(lastSlot ? NoteStore.MaxNotesPerAccount : 1, page!.Total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Patch_preserves_concurrent_changes_and_skips_deleted_rows(bool deleted)
    {
        var path = Path.Combine(Path.GetTempPath(), "ft-server-tests", $"{Guid.NewGuid():N}.db");
        try
        {
            var clock = new WriteClock();
            var database = new ServerDatabase(path, clock);
            database.Initialize();
            var user = new AccountStore(database).CreateUser("patch@example.com", "hash", PlanTier.Standard);
            var store = new NoteStore(database);
            var note = store.Create(user.Id, NoteKind.Word, "abc", "译", "en", "zh", "", "");
            // 在 PATCH 取写入时间时插入另一台设备的真实写入，稳定覆盖旧版读后覆盖的窗口。
            clock.BeforeWrite = () =>
            {
                if (deleted) Assert.True(store.SoftDelete(user.Id, note.Id));
                else Assert.NotNull(store.Update(user.Id, note.Id, null, "另一个设备"));
            };
            var result = store.Update(user.Id, note.Id, NoteKind.Phrase, null);
            if (deleted)
            {
                Assert.Null(result);
                Assert.Null(store.FindById(user.Id, note.Id));
                return;
            }
            Assert.Equal("另一个设备", result!.Note);
            Assert.Equal(NoteKind.Phrase, result.Kind);
            Assert.Equal(result, store.FindById(user.Id, note.Id));
        }
        finally
        {
            TestDatabase.Cleanup(path);
        }
    }

    private sealed class WriteClock : TimeProvider
    {
        public Action? BeforeWrite { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            var write = BeforeWrite;
            BeforeWrite = null;
            write?.Invoke();
            return DateTimeOffset.UtcNow;
        }
    }
}
