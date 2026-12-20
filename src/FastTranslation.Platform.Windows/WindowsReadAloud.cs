namespace FastTranslation.Platform.Windows;

/// <summary>所有桌面朗读入口共用一个通道；操作与状态变更由同一个界面线程串行调度。</summary>
public sealed class WindowsReadAloud
{
    private sealed record Playback(object Owner, CancellationTokenSource Cancellation);

    private readonly Func<bool> _speechInProgress;
    private readonly Action<string> _notify;
    private readonly Func<string, string?, CancellationToken, Task<bool>> _play;
    private Playback? _current;
    private Task _tail = Task.CompletedTask;

    /// <summary>只保存回调，首次点按时才创建系统语音引擎。</summary>
    public WindowsReadAloud(Func<bool> speechInProgress, Action<string> notify)
        : this(speechInProgress, notify, SystemSpeechReadAloudPlayer.PlayAsync) { }

    internal WindowsReadAloud(Func<bool> speechInProgress, Action<string> notify,
        Func<string, string?, CancellationToken, Task<bool>> play)
    {
        _speechInProgress = speechInProgress;
        _notify = notify;
        _play = play;
    }

    internal event Action? Changed;

    internal bool IsPlaying(object owner) => ReferenceEquals(_current?.Owner, owner);

    internal Task ToggleAsync(object owner, string text, string? language)
    {
        if (IsPlaying(owner)) return StopAllAsync();
        if (string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        if (_speechInProgress())
        {
            NotifyBusy();
            return Task.CompletedTask;
        }

        CancelCurrent();
        var request = new Playback(owner, new CancellationTokenSource());
        _current = request;
        var completion = PlayAfterAsync(_tail, request, text, language);
        _tail = completion;
        Changed?.Invoke();
        return completion;
    }

    internal void StopOwned(object owner)
    {
        if (IsPlaying(owner)) _ = StopAllAsync();
    }

    /// <summary>取消正在播放或排队的请求。返回的任务包括已经取消、但尚未释放输出设备的播放。</summary>
    public Task StopAllAsync()
    {
        if (_current is not null)
        {
            CancelCurrent();
            Changed?.Invoke();
        }
        return _tail;
    }

    private void CancelCurrent()
    {
        var previous = _current;
        _current = null;
        previous?.Cancellation.Cancel();
    }

    private async Task PlayAfterAsync(Task previous, Playback request, string text, string? language)
    {
        // 先登记尾任务再调用播放器。保留界面上下文，等旧设备释放后重查同传和入口归属。
        await Task.Yield();
        try
        {
            await previous;
            if (!ReferenceEquals(_current, request)) return;
            if (_speechInProgress())
            {
                NotifyBusy();
                return;
            }

            var played = await _play(text, language, request.Cancellation.Token);
            if (!played && ReferenceEquals(_current, request))
                _notify("没有匹配的朗读音色，请在 Windows 语音设置里添加对应语言的声音。");
        }
        catch (Exception ex)
        {
            // 驱动也可能以设备异常结束取消。旧请求不能弹错，更不能让其余入口的尾任务一起失败。
            if (ReferenceEquals(_current, request))
            {
                System.Diagnostics.Debug.WriteLine($"System speech failed: {ex.GetType().Name}");
                _notify("朗读失败，请检查 Windows 语音和播放设备。");
            }
        }
        finally
        {
            request.Cancellation.Dispose();
            if (ReferenceEquals(_current, request))
            {
                _current = null;
                Changed?.Invoke();
            }
        }
    }

    private void NotifyBusy() => _notify("语音翻译正在使用系统声音，请先暂停或结束后再朗读。");
}
