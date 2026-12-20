// 两端链接同一份纯规则，只切换命名空间，保留各自的公开类型和程序集边界。
#if FT_SERVER
namespace FastTranslation.Server.Domain;
#else
namespace FastTranslation.Core.Notes;
#endif

/// <summary>
/// 用户对一张卡的回忆程度。顺序有意义：值越大，卡片排得越远。
/// 线上字段名是 API 契约，不可改动。
/// </summary>
public enum ReviewGrade
{
    Forgot = 0,
    Fuzzy = 1,
    Familiar = 2,
    Known = 3,
}

/// <summary>
/// 两端共用固定复习阶梯。时间由调用方传入，确保预览与服务端排期采用同样的秒数。
/// </summary>
public static partial class ReviewSchedule
{
    public const int MaxStage = 7;

    /// <summary>评分后等待的秒数，按结果阶段索引。索引 0 表示「从未评分」。</summary>
    public static readonly IReadOnlyList<long> IntervalsSeconds = new long[]
    {
        0L, 600L, 86_400L, 259_200L, 604_800L, 1_209_600L, 2_419_200L, 4_838_400L,
    };

    /// <summary>
    /// 四个评分对应四个档位。「记住」首次就跳到 7 天后（用户已经会了，
    /// 没有理由今天再出现一次），之后每次成功逐档上移，最高到 56 天。
    /// 所有降档的下限都是阶段 1：阶段 0 保留给「从未评分」，
    /// 所以被遗忘的卡不会被降回新卡堆。
    /// </summary>
    public static int NextStage(int stage, ReviewGrade grade)
    {
        var current = Math.Clamp(stage, 0, MaxStage);
        return grade switch
        {
            ReviewGrade.Known => current >= 4 ? Math.Min(MaxStage, current + 1) : 4,
            ReviewGrade.Familiar => 3,
            ReviewGrade.Fuzzy => 2,
            _ => 1,
        };
    }

    /// <summary>结果阶段，以及用 unix 秒表示的绝对到期时间。</summary>
    public static (int Stage, long DueAt) Schedule(int currentStage, ReviewGrade grade, long nowUnix)
    {
        var stage = NextStage(currentStage, grade);
        return (stage, nowUnix + IntervalsSeconds[stage]);
    }

    /// <summary>无效评分返回 false，并把输出设为忘记。</summary>
    public static bool TryParseGrade(string? wire, out ReviewGrade grade)
    {
        switch ((wire ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "forgot": grade = ReviewGrade.Forgot; return true;
            case "fuzzy": grade = ReviewGrade.Fuzzy; return true;
            case "familiar": grade = ReviewGrade.Familiar; return true;
            case "known": grade = ReviewGrade.Known; return true;
            default: grade = ReviewGrade.Forgot; return false;
        }
    }

    /// <summary>未知枚举值沿用原协议的 known 兜底，与排期时的最低档不同。</summary>
    public static string ToWire(ReviewGrade grade) => grade switch
    {
        ReviewGrade.Forgot => "forgot",
        ReviewGrade.Fuzzy => "fuzzy",
        ReviewGrade.Familiar => "familiar",
        _ => "known",
    };
}
