namespace FastTranslation.App;

// 版本号取运行中的程序集。每次发布集中更新这里的短摘要和完整条目。
internal static class ReleaseNotes
{
    internal sealed record Item(string Title, string Description);

    internal static IReadOnlyList<Item> Highlights { get; } =
    [
        new("网页划词更顺手", "改善复杂网页选中文字后没有反应的问题。"),
        new("切换音频设备更稳定", "切换耳机或音箱后自动恢复采集，减少尾音丢失。"),
        new("文档重名自动另存", "导出时遇到同名文件，自动加序号，保留原有译稿。"),
    ];

    internal static IReadOnlyList<Item> Changes { get; } =
    [
        new("网页划词更顺手", "改善多层网页和部分桌面应用读不到选区的问题。"),
        new("截图快捷键可以改了", "在设置里更改截图翻译快捷键。遇到冲突，原快捷键仍可用。"),
        new("语音切换设备更稳定", "切换耳机或音箱后自动恢复采集，停止翻译时尽量保留尾音。"),
        new("文档重名自动另存", "导出时自动为同名文件添加序号，保留已有译稿。"),
        new("补译只发未完成的段落", "无法核对断点时暂停补译。旧版断点不再自动载入，重新翻译可能消耗额度。"),
        new("切换账号清理旧内容", "首页、单词本、复习和文档页不再显示上个账号的结果。"),
        new("单词本保留编辑中的备注", "保存期间切换条目或刷新，旧请求不会覆盖当前草稿。"),
        new("下载更新支持断点重试", "分段下载中断后从已下载的位置继续。安装前会检查是否还有任务在运行。"),
    ];
}
