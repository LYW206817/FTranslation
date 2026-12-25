using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private sealed record PendingHistory(SpeechHistoryStore Store, SpeechHistorySession Session);
    private Guid? _historyOwner;
    private SpeechHistoryStore? _speechStore;
    private PendingHistory? _pendingHistory;
    private CancellationTokenSource? _finishingHistory;
    private Task _historySaving = Task.CompletedTask;

    private void SyncSpeechHistoryOwner()
    {
        var owner = _account?.Session?.Profile.Id;
        if (owner == Guid.Empty) owner = null;
        if (owner == _historyOwner) return;

        // 续签不变更身份。真正切号时，旧浮窗和旧记录都不能留在新账号下。
        if (_historyOwner is not null) _speechWindow?.Close();
        _finishingHistory = null;
        _historyOwner = owner;
        _speechStore = owner is { } id ? new SpeechHistoryStore(_account!.BaseUrl, id, _settingsService.DirectoryPath) : null;
        _mainWindow?.UseSpeechHistory(_speechStore);
    }

    private void BeginSpeechHistory(SpeechTranscriptService subtitles, SpeechSessionOptions options, bool resume)
    {
        if (!resume) _finishingHistory = null;
        if (!_settings.IsSpeechHistoryEnabled || _speechStore is not { } store) return;
        if (!resume)
            _pendingHistory = new(store, new SpeechHistorySession(options.Mode, options.LiveTargetLanguage));
        _pendingHistory?.Session.BeginPart(subtitles);
    }

    private void OnHistoryPreferenceChanged()
    {
        if (!_settings.IsSpeechHistoryEnabled)
        {
            _pendingHistory?.Session.Discard();
            _pendingHistory = null;
            // 点结束后仍可能在等待标准模式尾句，开关在此期间仍对这一轮有效。
            _finishingHistory?.Cancel();
        }
        _mainWindow?.RefreshSpeechHistory();
    }

    private void FinishSpeechHistory()
    {
        if (_pendingHistory is not { } history) return;
        _pendingHistory = null;
        // 保存绑在旧连接的完成任务上。新一轮只等连接收尾，不等磁盘，也不以新账号替换旧账号。
        _historySaving = WriteSpeechHistoryAsync(history, _speechEnding, _historySaving);
    }

    private async Task WriteSpeechHistoryAsync(PendingHistory history, Task ending, Task previous)
    {
        using var saving = _finishingHistory = new CancellationTokenSource();
        try
        {
            var ready = Task.WhenAll(ending, previous);
            if (!await history.Store.SaveAfterAsync(history.Session, ready, saving.Token).ConfigureAwait(true)) return;
            if (!_reallyExiting && ReferenceEquals(history.Store, _speechStore))
                _mainWindow?.RefreshSpeechHistory();
        }
        catch (OperationCanceledException) when (saving.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace($"speech history save failed: {ex.GetType().Name}");
            if (!_reallyExiting && ReferenceEquals(history.Store, _speechStore))
                ToastWindow.Show("未能保存本次语音记录，请检查本机存储空间和权限。");
        }
        finally
        {
            if (ReferenceEquals(_finishingHistory, saving)) _finishingHistory = null;
        }
    }
}
