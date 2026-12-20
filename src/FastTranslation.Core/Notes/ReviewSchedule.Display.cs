namespace FastTranslation.Core.Notes;

// 仅客户端决定本地日界线与按钮展示，服务端不推测用户时区，也不依赖界面文案。
public static partial class ReviewSchedule
{
    /// <summary>四个按钮从左到右的显示顺序。</summary>
    public static readonly IReadOnlyList<ReviewGrade> AllGrades = new[]
    {
        ReviewGrade.Forgot, ReviewGrade.Fuzzy, ReviewGrade.Familiar, ReviewGrade.Known,
    };

    private static readonly string[] Labels =
    [
        "未排期", "10 分钟后", "1 天后", "3 天后", "7 天后", "14 天后", "28 天后", "56 天后",
    ];

    private static readonly string[] GradeLabels = ["忘记", "模糊", "熟悉", "记住"];

    /// <summary>
    /// 调用方本地日期的零点（unix 秒）。服务端不猜时区，新卡日配额按这个边界重置。
    /// <para>
    /// v101: 客户端原先用 <c>utcNow - utcNow % 86400</c>，UTC+8 用户的新卡配额实际在本地 08:00
    /// 才重置，且 00:00–08:00 存的卡会在 08:00 后从队列里消失。
    /// </para>
    /// </summary>
    public static long StartOfLocalDay(DateTimeOffset now) =>
        new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset).ToUnixTimeSeconds();

    /// <summary>每个评分按钮下方的小字说明（"7 天后"），本地推导，无需请求即可显示。</summary>
    public static string IntervalLabel(int stage) => Labels[Math.Clamp(stage, 0, MaxStage)];

    /// <summary>按评分顺序取按钮文案，越界时使用相邻端点。</summary>
    public static string Display(ReviewGrade grade) => GradeLabels[Math.Clamp((int)grade, 0, 3)];
}
