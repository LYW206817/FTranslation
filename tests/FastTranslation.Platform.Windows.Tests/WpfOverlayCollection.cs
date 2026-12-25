using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

/// <summary>WPF 浮窗测试共享进程级 ThemeManager/资源，必须在各自的 STA 线程上串行执行。</summary>
[CollectionDefinition("WpfOverlay", DisableParallelization = true)]
public sealed class WpfOverlayCollection
{
}
