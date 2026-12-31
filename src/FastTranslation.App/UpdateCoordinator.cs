using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

/// <summary>
/// 定时执行静默更新检查，外加从托盘/设置菜单进来的唯一手动入口。
///
/// 静默检查从不出声：断网、404、镜像有问题、结果已是最新——这些在用户眼里完全一样，
/// 因为一个会汇报自己失败的托盘应用只会变成噪音。
/// 只有「存在新版本」和用户显式的手动请求才会产生 UI；而手动请求是用对话框呈现的，
/// 因为托盘气泡会被 Windows 11 的通知设置吞掉，
/// 用户随后就分不清一次检查是在正常工作，还是已经坏掉了。
/// </summary>
internal sealed class UpdateCoordinator : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    private readonly DispatcherTimer _timer;
    private readonly TaskCompletionSource _firstRender = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<UpdateManifest, ReleaseVersion> _present;
    private readonly Action<UpdateCheckNotice> _show;
    private readonly Action _shutdown;
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<UpdateCheckResult>> _check;
    private readonly Action<string> _log;
    private Task _inFlight = Task.CompletedTask;
    private bool _interactive;
    private bool _disposed;

    public UpdateCoordinator(
        Dispatcher dispatcher,
        Action<UpdateManifest, ReleaseVersion> present,
        Action<UpdateCheckNotice> show,
        Action shutdown,
        Func<CancellationToken, Task<UpdateCheckResult>>? check = null,
        Action<string>? log = null)
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = CheckInterval };
        _present = present;
        _show = show;
        _shutdown = shutdown;
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = UpdateManifest.MaxManifestChars * 4,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("FastTranslation-Updater");
        _check = check ?? new UpdateChecker(_http, UpdateChannel.ManifestUrls, CurrentVersion, PublisherKey).CheckAsync;
        _log = log ?? UpdateLog.Write;
    }

    public static ReleaseVersion CurrentVersion
    {
        get
        {
            var info = typeof(UpdateCoordinator).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            // 1.1.0+<sha> —— 构建元数据不属于版本号的一部分
            return ReleaseVersion.TryParse(info, out var version) ? version : ReleaseVersion.None;
        }
    }

    /// <summary>
    /// 安装程序管着的副本（用户在向导里挑的目录）可以原地替换自己；解压出来的便携 zip
    /// 不行，会降级成「打开下载页」。
    /// </summary>
    public static bool IsInstalledCopy() =>
        InstallLayout.CanSelfUpdate(
            InstallDirectory(), InstallLayout.ReadRegisteredDirectory(), InstallLayout.ProtectedRoots());

    // UI 探针即使从正式安装目录启动，也不能读取、消耗安装器留给用户的首次启动记录。
    internal static bool IsOfficialInstalledCopy() =>
        Environment.GetEnvironmentVariable("FT_UITEST") is null
        && typeof(UpdateCoordinator).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "UpdateChannelBuild" && a.Value == "Official")
        && IsInstalledCopy();

    /// <summary>本次构建运行的目录；路径无法解析时为 null。</summary>
    public static string? InstallDirectory() =>
        Environment.ProcessPath is { Length: > 0 } exe ? Path.GetDirectoryName(Path.GetFullPath(exe)) : null;

    public void Start()
    {
        if (_disposed || _timer.IsEnabled) return;
        _timer.Tick += Timer_Tick;
        _timer.Start();
        _ = CheckAsync(interactive: false);
    }

    internal void FirstWindowRendered() => _firstRender.TrySetResult();

    private void Timer_Tick(object? sender, EventArgs e) => _ = CheckAsync(interactive: false);

    public Task CheckAsync(bool interactive)
    {
        if (_disposed) return Task.CompletedTask;
        // 启动、定时器、托盘和设置都在 UI 线程发起。手动检查复用在途请求，并保留可见反馈。
        if (!_inFlight.IsCompleted)
        {
            _interactive |= interactive;
            return _inFlight;
        }
        _interactive = interactive;
        return _inFlight = CheckCoreAsync();
    }

    private async Task CheckCoreAsync()
    {
        try
        {
            // 将首轮公钥导入和网络初始化移出 UI 线程，与账号恢复并行。
            var result = await Task.Run(() => _check(CancellationToken.None)).ConfigureAwait(true);
            if (_disposed) return;
            var current = CurrentVersion;
            switch (result.Status)
            {
                case UpdateCheckStatus.Available when result.Manifest is { } manifest:
                    _log($"check ok via {result.SourceUrl}");
                    _log($"update available: {manifest.Version} (running {current})");
                    // 登录窗或主窗首帧出现后才弹窗，避免结果先到却被启动窗口遮挡。
                    await _firstRender.Task.ConfigureAwait(true);
                    if (!_disposed) _present(manifest, current);
                    break;
                case UpdateCheckStatus.UpToDate:
                    _log($"check ok via {result.SourceUrl}");
                    _log($"up to date ({current})");
                    if (_interactive) _show(UpdateCheckNotice.UpToDate(current));
                    break;
                default:
                    _log($"check failed: {result.Detail}");
                    if (_interactive) _show(UpdateCheckNotice.Failed(UpdateChannel.ReleasesPageUrl));
                    break;
            }
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            _log($"check threw: {ex}");
            if (_interactive) _show(UpdateCheckNotice.Failed(UpdateChannel.ReleasesPageUrl));
        }
    }

    /// <summary>
    /// 运行安装程序并退出。安装程序会等本进程结束（它拿到了我们的 PID），装完后自己
    /// 启动新版本，所以应用不能再自己回来。
    /// </summary>
    public bool ApplyUpdate(UpdateManifest manifest, string setupPath, out string error)
    {
        if (!IsInstalledCopy() || !IsPublisherManifest(manifest))
        {
            error = "Manifest is not authorized for in-app installation.";
            return false;
        }
        if (!UpdateInstaller.LaunchInstaller(manifest, setupPath, Environment.ProcessId, InstallDirectory(), out error))
        {
            _log($"installer launch failed: {error}");
            return false;
        }
        _log($"installer launched: {setupPath}");
        _shutdown();
        return true;
    }

    private static string? PublisherKey => typeof(UpdateCoordinator).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(attribute => attribute.Key == "UpdateManifestPublicKey")
        .ToArray() is [var key] ? key.Value : null;

    internal static bool IsPublisherManifest(UpdateManifest manifest) =>
        manifest.Version.IsNewerThan(CurrentVersion) && manifest.VerifySignature(PublisherKey);

    internal HttpClient Http => _http;

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= Timer_Tick;
        _firstRender.TrySetResult();
        _http.Dispose();
    }
}
