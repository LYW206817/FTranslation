namespace FastTranslation.App;

// 版本号取运行中的程序集。每次发布集中更新这里的短摘要和完整条目。
internal static class ReleaseNotes
{
    internal sealed record Item(string Title, string Description);

    internal static IReadOnlyList<Item> Highlights { get; } =
    [
        new("字幕浮窗随内容调整宽度", "移开鼠标，边框和工具栏收起，字幕留在画面上。"),
        new("长文可以逐段对照", "划词翻译长文时，切到对照视图就能按段阅读。"),
        new("原文和译文都能朗读", "点语言旁的喇叭，听完整原文或译文。"),
    ];

    internal static IReadOnlyList<Item> Changes { get; } =
    [
        new("字幕浮窗自动调宽", "默认跟随字幕长短调整宽度，短句少占画面。"),
        new("移开鼠标，只留字幕", "边框和工具栏自动收起，移回浮窗即可操作。"),
        new("开始翻译前就能调好浮窗", "在「语音翻译」点「手动调节」，再拖动浮窗边缘。"),
        new("切换视频时减少串句", "确认切换后，上一段迟到的译文只补到全文。"),
        new("划词长文逐段对照", "将长文切换到对照视图，按段落查看原文和译文。"),
        new("原文和译文分别朗读", "划词卡两侧各有一个喇叭，原文折叠后也能听。"),
    ];
}
