using System.Runtime.InteropServices;
using FastTranslation.Core.Audio;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private const int DeviceRebindDelayMs = 1_500;
    private const int TailBufferSamples = 1_600 * 4;

    private WasapiLoopbackCapture? _speechCapture;
    private AudioResampler? _speechResampler;
    // v210: 设备连续失效会并发触发两次重建，两个采集线程共用非线程安全的重采样器。
    private int _speechCaptureRestarting;

    private AudioResampler CreateSpeechResampler(int sampleRate, int channels) =>
        new(sampleRate, channels, boostQuietSpeech: _speechWindow?.Mode == FastTranslation.Core.Speech.SpeechMode.Live);

    // 回环采集：设备给的是混音格式（典型 48k×2ch float32），重采样成 16k mono PCM16 喂给协调器。
    // 独立成方法是为了设备切换时只重建采集，字幕与网络连接都保得住
    private void StartSpeechCapture()
    {
        var capture = new WasapiLoopbackCapture();
        _speechCapture = capture;
        capture.Started += format =>
        {
            if (!ReferenceEquals(_speechCapture, capture)) return;
            _speechResampler = CreateSpeechResampler(format.SampleRate, format.Channels);
        };
        capture.DataAvailable += block =>
        {
            // 旧采集线程收尾前还可能再送一块数据，不能灌进新会话。
            if (!ReferenceEquals(_speechCapture, capture)) return;
            PumpSpeechAudio(block);
        };
        // v79: 切换默认播放设备时旧回环会话必然失效——重建采集而不是结束会话，
        // 用户感知只是字幕停顿一秒多
        capture.DeviceInvalidated += () => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_speechCapture, capture)) return;
            ObserveCaptureRestart(RestartSpeechCaptureAsync());
        });
        capture.Failed += ex => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_speechCapture, capture)) return;
            // 用户只需要知道「声音没采到」，WASAPI 的英文异常留给诊断日志。
            Trace($"speech capture failed: {ex.GetType().Name}: {ex.Message}");
            EndSpeechSession("系统声音采集失败，请检查音频设备后重试。");
        });
        capture.Start();
    }

    private async Task RestartSpeechCaptureAsync()
    {
        if (_speechCoordinator is not { } coordinator) return;
        // 蓝牙耳机/扩展坞切换端点会连续触发 DeviceInvalidated；没有防重入时
        // 两个任务各自在 1.5 秒后建一条采集，前一条线程和 COM 对象就泄漏了。
        if (Interlocked.Exchange(ref _speechCaptureRestarting, 1) == 1) return;
        try
        {
            var stale = _speechCapture;
            _speechCapture = null;
            _speechResampler = null;
            var staleEnding = stale is null ? Task.CompletedTask : Task.Run(stale.Dispose);
            // 给音频引擎留出端点切换的时间；设备失效后立刻重开常常拿不到新端点
            await Task.WhenAll(Task.Delay(DeviceRebindDelayMs), staleEnding).ConfigureAwait(true);
            // 设备切换期间可能已经结束并重开，旧回调不能替换新一轮的采集器。
            if (!ReferenceEquals(_speechCoordinator, coordinator)) return;
            StartSpeechCapture();
        }
        finally
        {
            Volatile.Write(ref _speechCaptureRestarting, 0);
        }
    }

    // 采集线程回调：float32 混音块 → 下混+线性插值+PCM16 → 推给协调器环形缓冲
    private void PumpSpeechAudio(byte[] block)
    {
        var resampler = _speechResampler;
        var coordinator = _speechCoordinator;
        if (resampler is null || coordinator is null) return;
        var floats = MemoryMarshal.Cast<byte, float>(block);
        var output = new byte[resampler.MaxOutputBytes(floats.Length)];
        var written = resampler.Process(floats, output);
        if (written <= 0) return;
        _speechTrace?.Audio(SpeechPoint.Capture, output.AsSpan(0, written));
        coordinator.PushAudio(output.AsSpan(0, written));
    }

    private void FlushSpeechTail(AudioResampler resampler, SpeechTranslationCoordinator coordinator)
    {
        // 重采样器内部还压着不足一块的样本（最多 100ms），收尾时补发一次，
        // 否则每段话的尾巴都会被吞掉，字幕末尾缺字。
        try
        {
            var tail = new byte[resampler.MaxOutputBytes(TailBufferSamples)];
            var count = resampler.Flush(tail);
            if (count > 0)
            {
                _speechTrace?.Audio(SpeechPoint.Capture, tail.AsSpan(0, count));
                coordinator.PushAudio(tail.AsSpan(0, count));
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 协调器已进入 Finishing 时 PushAudio 会拒绝，收尾补发失败不影响结束流程
        }
    }

    private static Task StopSpeechCaptureAsync(WasapiLoopbackCapture? capture)
    {
        if (capture is null) return Task.CompletedTask;
        // Stop() 内部 Join 等采集线程退出（最多 2s）。这是 UI 线程，同步等会把窗口冻住，
        // 所以甩到后台；采集线程之后的回调因 _speechResampler/_speechCoordinator 已置空而直接返回
        return Task.Run(() =>
        {
            try
            {
                capture.Stop();
                capture.Dispose();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // 采集设备已被拔掉或已释放时 Stop/Dispose 会抛，收尾阶段吞掉
            }
        });
    }

    // 重绑任务由设备回调发起，没人等待它；只向本轮浮窗报告异常，不能中断后续会话。
    private void ObserveCaptureRestart(Task task)
    {
        const string failureMessage = "切换音频设备后恢复失败";
        var generation = Volatile.Read(ref _speechGeneration);
        _ = task.ContinueWith(
            t =>
            {
                // OnlyOnFaulted 保证此处一定有聚合异常。
                var ex = t.Exception!.GetBaseException();
                // 任务链里的异常文本可能是英文 .NET 消息或空引用，界面只给可行动的中文结论。
                Trace($"speech task failed: {failureMessage}: {ex.GetType().Name}: {ex.Message}");
                Dispatcher.BeginInvoke(() =>
                {
                    // 设备重绑失败可能晚于用户重开，不得把新一轮也关掉。
                    if (generation == Volatile.Read(ref _speechGeneration))
                        EndSpeechSession(failureMessage + "，请稍后重试。");
                });
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }
}
