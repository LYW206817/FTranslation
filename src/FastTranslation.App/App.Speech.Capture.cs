using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private SpeechCaptureSession? _speechCapture;

    // 设备重绑期间仍保留本次会话的采集对象。新会话不读旧会话的重绑状态。
    private void StartSpeechCapture(SpeechTranslationCoordinator coordinator, bool live)
    {
        if (_speechCapture is not null || !ReferenceEquals(_speechCoordinator, coordinator)) return;
        var trace = _speechTrace;
        var capture = new SpeechCaptureSession(live, pcm =>
        {
            trace?.Audio(SpeechPoint.Capture, pcm);
            coordinator.PushAudio(pcm);
        });
        _speechCapture = capture;
        capture.Failed += error => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_speechCapture, capture)) return;
            Trace($"speech capture failed: {error.GetType().Name}: {error.Message}");
            EndSpeechSession(error is NotSupportedException
                ? "系统声音格式不受支持，请在设备设置中选择 PCM 或浮点格式。"
                : "系统声音采集失败，请检查音频设备后重试。");
        });
        capture.Start();
    }
}
