namespace FastTranslation.Core;

/// <summary>物理像素下的屏幕坐标点（鼠标钩子 / UIA 坐标）。</summary>
public readonly record struct ScreenPoint(int X, int Y);

/// <summary>物理像素下的屏幕矩形。</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public bool Contains(ScreenPoint p) => p.X >= X && p.X < X + Width && p.Y >= Y && p.Y < Y + Height;
}

public enum CaptureMethod
{
    UiAutomation,
    ClipboardFallback,
    LocalSelection,
}

public sealed record CapturedSelection(
    string Text,
    IReadOnlyList<ScreenRect> Rects,
    ScreenPoint Anchor,
    CaptureMethod Method,
    string SourceProcessName,
    long SourceWindowHandle,
    int[]? SourceElementRuntimeId,
    bool IsWritable,
    bool AnchorAtCursor = false)
{
    /// <summary>识别到了编辑区，但还没有可复核的单一选区。结果卡保留禁用的写回入口。</summary>
    public bool IsUnverifiedEditor { get; init; }

    /// <summary>仅有剪贴板文本、控件标识或窗口句柄中的一项，均不足以允许写回。</summary>
    public bool CanWriteBack => IsWritable && !IsUnverifiedEditor && Method == CaptureMethod.UiAutomation
        && SourceWindowHandle != 0 && SourceElementRuntimeId is { Length: > 0 } && Text.Length > 0;

    /// <summary>拖选后需要重读或整理 PDF 时保留的按下位置（物理像素），与本次 Anchor 配对。</summary>
    public ScreenPoint? DragStart { get; init; }

    public static CapturedSelection Empty(ScreenPoint anchor) => new(
        string.Empty, Array.Empty<ScreenRect>(), anchor, CaptureMethod.UiAutomation,
        string.Empty, 0, null, IsWritable: false);

    /// <summary>UIA 未能识别来源控件。窗口信息仅供定位和提示。
    /// 原控件标识缺失时禁止模拟复制或写回，后续重读也不能为它补授权限。</summary>
    public static CapturedSelection Failed(ScreenPoint anchor, string processName, long windowHandle) => new(
        string.Empty, Array.Empty<ScreenRect>(), anchor, CaptureMethod.UiAutomation,
        processName ?? string.Empty, windowHandle, null, IsWritable: false);
}

public enum TriggerKind
{
    DragSelect,
    DoubleClick,
    TripleClick,
    Hotkey,
    PillClick,
}

public sealed record TriggerEvent(
    TriggerKind Kind,
    ScreenPoint Point,
    long SourceWindowHandle,
    string SourceProcessName,
    long TimestampMs);
