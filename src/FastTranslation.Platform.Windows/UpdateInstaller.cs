using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using FastTranslation.Core;
using Microsoft.Win32.SafeHandles;

namespace FastTranslation.Platform.Windows;

/// <summary>
/// 更新器所有会碰到这台机器的动作都在这里：镜像回退与校验后下载。
///
/// 应用更新不在这里做。应用把下载好的 Inno Setup 安装包以分离方式启动，
/// 然后立刻退出；文件替换由安装器负责，它再通过自己的 [Run] 条目
/// 重新启动新构建。反正也没法在运行中的进程内部替换 exe，
/// 单独写一个应用进程只会多出一样需要保活的东西，而安装器要改写的
/// 恰恰就是启动它的那些文件。
/// </summary>
public static class UpdateInstaller
{
    private const string GitHubHost = "github.com";

    /// <summary>
    /// github.com release 下载用的代理前缀，按顺序尝试。ghfast.top 实测已死（连接从未建立，
    /// 5 秒超时），gh-proxy 在 2026-11-18 实测返回 HTML 而不是文件，两者都已移除：一个连不通
    /// 的候选只会让用户多等一次超时。当前安装包由 OSS 直链提供，这里不再需要任何前缀。
    /// </summary>
    private static readonly string[] ProxyPrefixes = [];

    // 8 MiB：低于这个值时，每段额外的 TLS+请求往返开销超过
    // 并发带来的收益，而这里唯一会下载的文件就是约 46 MB 的安装包。
    private const long SegmentThresholdBytes = 8L * 1024 * 1024;

    // 在目标链路上实测：32 个套接字跑到 1.09 MB/s，单连接只有 22-35 KB/s；64 个
    // 是 1.65 MB/s——1.5 倍的收益不值得为共享的单客户端限流再多开 32 个套接字。
    private const int MaxSegments = 32;

    // 1 MiB 能让 46.7 MB 的安装包用满 32 个连接，而单个被限速的套接字
    // 在收尾时最多只会拖住这么多字节。
    private const long SegmentSizeBytes = 1L * 1024 * 1024;

    // 每段最多尝试 4 次，每次从上一次停下的字节继续，所以一次尝试不浪费
    // 字节：一条连 4 次都丢掉同一区间的链路，根本传不了这个文件。
    private const int SegmentAttempts = 4;

    // 高于这条链路单套接字 22 KB/s 的下限，又低于被限速套接字衰减后的
    // 几 KB/s：这种套接字会把整次下载卡在 97%，所以丢掉它重新请求。
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(10);
    private const long StallFloorBytes = 60L * 1024;

    public static string UpdatesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTranslation", "updates");

    /// <summary>
    /// 按尝试顺序给出下载候选。大陆网络无法完成 github.com release 的
    /// 下载(实测 objects.githubusercontent.com 只有约 9 KB/s，46 MB 要一个半小时)，
    /// 而同一个 URL 走 gh 代理能到 0.3-2 MB/s——所以对 github.com 先走代理、
    /// 直连主机作为兜底。
    ///
    /// 其他主机一律不动。这些代理只会说 GitHub 的语言：给一个非 GitHub URL
    /// 加上前缀，会把本来能成功的下载变成必然失败，所以这份列表按主机
    /// 逐个拼出来，而不是事后再改写。
    ///
    /// api.github.com 报告 release 资产用的是 assets.githubusercontent.com，
    /// 但浏览器里的 URL 永远是规范形式，所以只对 github.com 做重排序。
    /// </summary>
    internal static IReadOnlyList<string> MirrorCandidates(string url)
    {
        var candidates = new List<string> { url };
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return candidates;
        if (!uri.Host.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase)) return candidates;

        var ordered = new List<string>();
        foreach (var prefix in ProxyPrefixes) AddOnce(ordered, prefix + url);
        AddOnce(ordered, url);

        // 在某些网络上，github.com 与 www.github.com 的重置连接行为不同
        AddOnce(ordered, "https://www.github.com" + uri.PathAndQuery);
        return ordered;
    }

    private static void AddOnce(List<string> candidates, string candidate)
    {
        if (!candidates.Contains(candidate, StringComparer.OrdinalIgnoreCase)) candidates.Add(candidate);
    }

    /// <summary>
    /// 对一个该长度的文件，按顺序、首尾相接给出要并行抓取的字节区间。
    /// 长度低于阈值时只给一段，调用方正是靠这一点识别「不要分段」——
    /// 对真实文件来说，这份计划永远不会返回空列表。
    /// </summary>
    internal static IReadOnlyList<(long Start, long Length)> PlanSegments(long totalLength)
    {
        if (totalLength <= 0) return Array.Empty<(long, long)>();
        if (totalLength < SegmentThresholdBytes) return new[] { (0L, totalLength) };

        var wanted = totalLength / SegmentSizeBytes + (totalLength % SegmentSizeBytes == 0 ? 0 : 1);
        var count = (int)Math.Min(MaxSegments, wanted);
        var perSegment = totalLength / count;

        // 前 'extra' 段各多分一个字节，这样没有字节因整除而丢失
        var extra = totalLength % count;
        var segments = new List<(long Start, long Length)>(count);
        long start = 0;
        for (var i = 0; i < count; i++)
        {
            var length = perSegment + (i < extra ? 1 : 0);
            segments.Add((start, length));
            start += length;
        }
        return segments;
    }

    public static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>先比大小(便宜，能抓住传输中断)，再校验哈希。</summary>
    public static bool VerifyDownload(string path, string expectedSha256, long expectedSize, out string reason)
    {
        var info = new FileInfo(path);
        if (!info.Exists) { reason = "file missing"; return false; }
        if (expectedSize > 0 && info.Length != expectedSize)
        {
            reason = $"size {info.Length} != {expectedSize}";
            return false;
        }
        var actual = Sha256OfFile(path);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"sha256 {actual} != {expectedSha256}";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    public sealed record DownloadResult(bool Success, string? Path, string Detail);

    /// <summary>
    /// 下载并校验安装包。进度以当前候选文件的完整比例计，分段内续传不回退。
    /// 放弃半成品改下整包时从零重新计量，只有校验并保存成功才报告 1。
    /// </summary>
    public static Task<DownloadResult> DownloadAsync(
        HttpClient http,
        UpdateManifest manifest,
        IProgress<double>? progress,
        CancellationToken cancellationToken) =>
        DownloadAsync(http, manifest, progress, cancellationToken, UpdatesDirectory, UpdateLog.Write);

    internal static async Task<DownloadResult> DownloadAsync(HttpClient http, UpdateManifest manifest,
        IProgress<double>? progress, CancellationToken cancellationToken, string outputDirectory, Action<string>? log = null)
    {
        Directory.CreateDirectory(outputDirectory);

        var fileName = FileNameFor(manifest);
        var partPath = Path.Combine(outputDirectory, fileName + ".part");
        var finalPath = Path.Combine(outputDirectory, fileName);
        var failures = new List<string>();
        var receivedProgress = new ProgressAggregator(manifest.SizeBytes, progress);

        if (await TrySegmentedAsync(http, manifest, partPath, finalPath, receivedProgress, failures, log, cancellationToken)
            .ConfigureAwait(false))
        {
            progress?.Report(1);
            return new DownloadResult(true, finalPath, $"{manifest.DownloadUrl} (segmented)");
        }

        foreach (var candidate in MirrorCandidates(manifest.DownloadUrl))
        {
            try
            {
                receivedProgress.BeginWholeFile();
                await DownloadWholeAsync(http, candidate, partPath, receivedProgress, cancellationToken).ConfigureAwait(false);
                if (!TryCommitDownload(manifest, partPath, finalPath, out var reason, cancellationToken))
                {
                    failures.Add($"{candidate} -> {reason}");
                    TryDelete(partPath);
                    continue;
                }

                progress?.Report(1);
                return new DownloadResult(true, finalPath, candidate);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDelete(partPath);
                throw;
            }
            catch (Exception ex)
            {
                failures.Add($"{candidate} -> {ex.GetType().Name}: {ex.Message}");
                TryDelete(partPath);
            }
        }
        return new DownloadResult(false, null, string.Join(" | ", failures));
    }

    private static bool TryCommitDownload(UpdateManifest manifest, string partPath, string finalPath,
        out string reason, CancellationToken cancellationToken)
    {
        if (!VerifyDownload(partPath, manifest.Sha256, manifest.SizeBytes, out reason)) return false;
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(partPath, finalPath, overwrite: true);
        return true;
    }

    private static async Task DownloadWholeAsync(HttpClient http, string candidate, string partPath,
        ProgressAggregator progress, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");

        var timeout = ReadTimeout(http);
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = File.Create(partPath);
        var buffer = new byte[81920];
        long received = 0;
        int read;
        while ((read = await ReadWithTimeoutAsync(source, buffer, timeout, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (read > progress.TotalLength - received) throw new InvalidDataException("size exceeds manifest");
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            progress.ReportBytes(received);
        }
    }

    /// <summary>
    /// 用并行区间下载安装包，并在 <paramref name="finalPath"/> 留下一个
    /// 通过校验的文件。服务器或链路单纯不支持这条路时返回 false，
    /// 原因追加到 <paramref name="failures"/>，而不是抛异常，
    /// 好让调用方回退到逐个候选的串行下载。
    /// </summary>
    private static async Task<bool> TrySegmentedAsync(
        HttpClient http,
        UpdateManifest manifest,
        string partPath,
        string finalPath,
        ProgressAggregator progress,
        List<string> failures,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        var plan = PlanSegments(manifest.SizeBytes);
        if (plan.Count < 2) return false;

        try
        {
            var failure = await ProbeRangesAsync(http, manifest, cancellationToken).ConfigureAwait(false)
                ?? await WriteSegmentsAsync(http, manifest, plan, partPath, progress, cancellationToken).ConfigureAwait(false);
            if (failure is not null) return AbandonSegmented(failures, manifest.DownloadUrl, partPath, log, failure);
            return TryCommitDownload(manifest, partPath, finalPath, out var reason, cancellationToken)
                || AbandonSegmented(failures, manifest.DownloadUrl, partPath, log, reason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDelete(partPath);
            throw;
        }
        catch (Exception ex)
        {
            return AbandonSegmented(failures, manifest.DownloadUrl, partPath, log, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task<string?> ProbeRangesAsync(HttpClient http, UpdateManifest manifest,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, manifest.DownloadUrl);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var probe = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (probe.StatusCode != HttpStatusCode.PartialContent)
            return $"probe HTTP {(int)probe.StatusCode} instead of 206";

        var range = probe.Content.Headers.ContentRange;
        return MatchesRange(range, 0, 0, manifest.SizeBytes)
            ? null : $"probe Content-Range {range} inconsistent with manifest {manifest.SizeBytes}";
    }

    private static bool MatchesRange(ContentRangeHeaderValue? range, long from, long to, long size) =>
        range?.From == from && range.To == to && range.Length == size
        && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase);

    // 先预分配再并行写入。所有分段退出并关闭写句柄后，调用方才能回读校验或安全回退。
    private static async Task<string?> WriteSegmentsAsync(HttpClient http, UpdateManifest manifest,
        IReadOnlyList<(long Start, long Length)> plan, string partPath, ProgressAggregator progress,
        CancellationToken cancellationToken)
    {
        var failures = new ConcurrentBag<string>();
        using var handle = File.OpenHandle(partPath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous);
        await RandomAccess.WriteAsync(handle, new byte[1], manifest.SizeBytes - 1, cancellationToken).ConfigureAwait(false);
        var segments = new Task[plan.Count];
        for (var i = 0; i < plan.Count; i++)
        {
            var segment = plan[i];
            segments[i] = Task.Run(
                () => DownloadSegmentAsync(http, manifest.DownloadUrl, handle, segment, progress, failures, cancellationToken),
                cancellationToken);
        }
        await Task.WhenAll(segments).ConfigureAwait(false);
        return failures.IsEmpty ? null : string.Join(", ", failures);
    }

    /// <summary>
    /// 放弃分段路线：记下原因，清理半成品文件，并在 update.log 里
    /// 留一条痕迹——回退路线的耗时约是原来的二十倍，
    /// 更新慢得离谱的用户得能看出是哪个条件把它逼上了慢路。
    /// </summary>
    private static bool AbandonSegmented(
        List<string> failures, string url, string partPath, Action<string>? log, string detail)
    {
        failures.Add($"{url} -> segmented {detail}");
        log?.Invoke($"segmented download abandoned ({detail})");
        TryDelete(partPath);
        return false;
    }

    private static async Task DownloadSegmentAsync(
        HttpClient http,
        string url,
        SafeFileHandle handle,
        (long Start, long Length) segment,
        ProgressAggregator progress,
        ConcurrentBag<string> failures,
        CancellationToken cancellationToken)
    {
        long written = 0;
        string lastError = "no attempt made";
        for (var attempt = 0; attempt < SegmentAttempts; attempt++)
        {
            try
            {
                // 重试从停下的字节继续，所以一次套接字重置只多一个短请求，
                // 而不是整段重来
                await ReadSegmentAsync(http, url, handle, segment.Start + written, segment.Start + segment.Length - 1,
                    progress.TotalLength, Commit, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = $"{ex.GetType().Name}: {ex.Message}";
            }
        }
        failures.Add($"range {segment.Start}+{segment.Length}: {lastError}");

        // 只有本段的单一写入者推进游标。连接随后断开也不丢失已写入的偏移。
        void Commit(int bytes)
        {
            written += bytes;
            progress.Advance(bytes);
        }
    }

    private static async Task ReadSegmentAsync(
        HttpClient http, string url, SafeFileHandle handle, long from, long to, long totalLength,
        Action<int> commit, CancellationToken cancellationToken)
    {
        if (from > to) return;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(from, to);
        using var response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException($"range {from}-{to} -> HTTP {(int)response.StatusCode}");

        if (!MatchesRange(response.Content.Headers.ContentRange, from, to, totalLength))
            throw new HttpRequestException($"range {from}-{to} returned an inconsistent Content-Range");
        var timeout = ReadTimeout(http);
        var expected = to - from + 1;
        var buffer = new byte[81920];
        long written = 0;
        long windowBytes = 0;
        var windowStart = Stopwatch.GetTimestamp();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        while (written < expected)
        {
            var wanted = (int)Math.Min(buffer.Length, expected - written);
            var read = await ReadWithTimeoutAsync(source, buffer.AsMemory(0, wanted), timeout, cancellationToken)
                .ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException($"range {from}-{to} ended at {written}");

            await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), from + written, cancellationToken)
                .ConfigureAwait(false);
            written += read;
            windowBytes += read;
            commit(read);

            // 一条活着但爬得极慢的连接远不如一条新连接：丢掉它，
            // 在新连接上从这个字节续传，而不是干等。
            if (written == expected || Stopwatch.GetElapsedTime(windowStart) < StallWindow) continue;
            if (windowBytes < StallFloorBytes)
                throw new IOException(
                    $"range {from}-{to} stalled at {written} ({windowBytes} B in {StallWindow.TotalSeconds:F0} s)");

            windowStart = Stopwatch.GetTimestamp();
            windowBytes = 0;
        }
    }

    private static TimeSpan ReadTimeout(HttpClient http) =>
        http.Timeout > TimeSpan.Zero && http.Timeout < StallWindow ? http.Timeout : StallWindow;

    // ResponseHeadersRead 返回后 HttpClient 的超时不再覆盖正文。只对单次无进展读取计时，
    // 不限制整份安装包的总时长。调用方取消必须按取消退出，不能被误判成一次可重试的断流。
    private static async ValueTask<int> ReadWithTimeoutAsync(Stream stream, Memory<byte> buffer,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        read.CancelAfter(timeout);
        try
        {
            var pending = stream.ReadAsync(buffer, read.Token);
            if (pending.IsCompletedSuccessfully) return pending.Result;
            return await pending.AsTask().WaitAsync(read.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && read.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for update data.", ex);
        }
    }

    /// <summary>当前文件已写入的进度。校验并移动成功后才由调用者报告 100%。</summary>
    private sealed class ProgressAggregator(long totalLength, IProgress<double>? progress)
    {
        private readonly Lock _gate = new();
        private long _received;
        private double _reported;
        internal long TotalLength => totalLength;

        // 调用时所有分段都已退出，旧文件也已经放弃。保留旧高水位会让新下载一直显示 99% 和零速率。
        public void BeginWholeFile()
        {
            if (_reported == 0) return;
            _reported = 0;
            progress?.Report(0);
        }

        public void Advance(long bytes) => ReportBytes(Interlocked.Add(ref _received, bytes));

        public void ReportBytes(long received)
        {
            if (progress is null || totalLength <= 0) return;
            var value = Math.Min(0.99, received / (double)totalLength);
            lock (_gate)
            {
                if (value <= _reported) return;
                _reported = value;
                progress.Report(value);
            }
        }
    }

    private static string FileNameFor(UpdateManifest manifest)
    {
        var name = Path.GetFileName(Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out var uri)
            ? uri.AbsolutePath
            : manifest.DownloadUrl);
        if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = $"FastTranslation-{manifest.Version}-Setup.exe";
        return name;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>
    /// 以分离方式启动安装器并立即返回；调用方必须紧接着退出。
    /// /SILENT 保留进度窗口(用户得看见有事在发生)，
    /// /SUPPRESSMSGBOXES 让它无需交互。我们自己的 PID 通过自定义的
    /// /UPDATEPID= 开关带过去，安装器就能等本进程真正消失后再替换
    /// exe——托盘应用会取消普通的 WM_CLOSE，Restart Manager 清不掉它。
    /// 在这里关闭应用也不行：调用方不能阻塞。
    /// /DIR 重复指定副本运行的目录，这样静默运行不会漂到默认位置：
    /// 这种模式下，用户选目录的那个向导页根本不会出现。
    /// </summary>
    public static bool LaunchInstaller(
        UpdateManifest manifest, string setupPath, int ownProcessId, string? installDirectory, out string error) =>
        LaunchInstaller(manifest, setupPath, ownProcessId, installDirectory,
            info => { using var process = Process.Start(info); }, out error);

    internal static bool LaunchInstaller(
        UpdateManifest manifest, string setupPath, int ownProcessId, string? installDirectory,
        Action<ProcessStartInfo> start, out string error)
    {
        try
        {
            if (!VerifyDownload(setupPath, manifest.Sha256, manifest.SizeBytes, out error))
                return false;

            start(new ProcessStartInfo
            {
                FileName = setupPath,
                Arguments = BuildInstallerArguments(ownProcessId, installDirectory),
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    public static string BuildInstallerArguments(int ownProcessId, string? installDirectory)
    {
        var arguments = $"/SILENT /SUPPRESSMSGBOXES /NORESTART /UPDATEPID={ownProcessId}";
        if (string.IsNullOrWhiteSpace(installDirectory)) return arguments;
        var trimmed = installDirectory.Trim();
        var quoted = trimmed.Contains(' ', StringComparison.Ordinal) ? $"\"{trimmed}\"" : trimmed;
        return $"{arguments} /DIR={quoted}";
    }
}

/// <summary>
/// 更新器自己的痕迹文件。这里的诊断很重要：一次静默失败的更新
/// 会把用户留在旧版本上，而没有任何可见症状。
/// </summary>
public static class UpdateLog
{
    private static readonly object Gate = new();

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTranslation", "update.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > 512 * 1024) info.Delete();
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}