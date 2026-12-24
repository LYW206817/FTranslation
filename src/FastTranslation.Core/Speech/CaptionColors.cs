namespace FastTranslation.Core.Speech;

/// <summary>电影字幕色板。选到同明度的组合时，保留刚选的一侧，另一侧自动换成高对比色。</summary>
public sealed record CaptionColors(string Background, string Text)
{
    private const string Black = "#000000";
    private const string White = "#FFFFFF";
    private const string Ink = "#172033";
    private const string Mist = "#ECEEF1";

    public static CaptionColors Default { get; } = new(Black, White);

    public static IReadOnlyDictionary<string, string> Backgrounds { get; } =
        new Dictionary<string, string>
        {
            [Black] = "纯黑", ["#142440"] = "深蓝", ["#103531"] = "松绿", ["#302340"] = "深紫", [Mist] = "浅灰"
        }.AsReadOnly();

    public static IReadOnlyDictionary<string, string> Texts { get; } =
        new Dictionary<string, string>
        {
            [White] = "纯白", ["#FFE08A"] = "暖黄", ["#A4F4D5"] = "薄荷", ["#AFDAFF"] = "浅蓝", [Ink] = "墨黑"
        }.AsReadOnly();

    public bool UsesLightBackground() => Background == Mist;

    internal bool IsValid() => Background is not null && Text is not null
        && Backgrounds.ContainsKey(Background) && Texts.ContainsKey(Text) && UsesLightBackground() == (Text == Ink);

    public CaptionColors WithBackground(string color) => new(color,
        color == Mist ? Ink : Text == Ink ? White : Text);

    public CaptionColors WithText(string color) => new(
        color == Ink ? Mist : UsesLightBackground() ? Black : Background, color);
}
