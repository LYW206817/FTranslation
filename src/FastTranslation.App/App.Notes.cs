using FastTranslation.App.Pages;
using FastTranslation.Core.Account;
using FastTranslation.Core.Notes;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private const string SignInToSave = "先在账号里登录，保存的单词才能跨设备同步";
    private const string SaveFailed = "保存没成功，稍后再试一次";

    // 同一账号登出再登回也属于新会话，旧请求不能在新会话里弹提示。
    private bool IsCurrentSession(AccountCoordinator account, long generation) =>
        ReferenceEquals(account, _account) && account.SessionGeneration == generation;

    private static string SaveErrorMessage(AccountError error) =>
        error.Code == AccountErrorCode.NotSignedIn ? SignInToSave : error.Display;

    /// <summary>笔记保存在服务端；未登录时引导用户进入账号页，不在本机生成副本。</summary>
    private async void OnSaveRequested()
    {
        if (_lastResult is not { Succeeded: true } result) return;
        if (_account is not { IsSignedIn: true } account)
        {
            _card?.ShowNotice(SignInToSave);
            ShowAccount();
            return;
        }

        var selection = _lastSelection;
        // 即便两次选中的文字恰好相同，前一次的回执也不能收走或改写新卡片。
        bool IsCurrentCard() => ReferenceEquals(_lastResult, result) && ReferenceEquals(_lastSelection, selection);
        var generation = account.SessionGeneration;
        var sourceText = string.IsNullOrWhiteSpace(result.RequestText)
            ? selection.Text
            : result.RequestText;
        var originApp = ForegroundInfo.ProcessName();
        try
        {
            var saved = await account.SaveNoteAsync(
                NoteClassifier.Classify(sourceText),
                sourceText,
                result.TranslatedText,
                result.SourceLanguage,
                result.TargetLanguage,
                result.Model,
                originApp,
                CancellationToken.None,
                // 本地词库命中的单词卡把词性/多义项一起存进单词本，复习时才有词典可看
                dictionary: result.Dictionary);
            if (IsCurrentSession(account, generation)) ShowCardSaveResult(saved, IsCurrentCard());
        }
        catch (Exception ex)
        {
            Trace($"save note: {ex}");
            if (IsCurrentSession(account, generation) && IsCurrentCard())
            {
                _card?.ShowNotice(SaveFailed);
            }
        }
    }

    private void ShowCardSaveResult(AccountApiResult<Note> saved, bool isCurrentCard)
    {
        if (saved.Succeeded)
        {
            // 旧卡片的成功回执仍应可见，但只能在默认位置提示，不能收起新卡片。
            var origin = isCurrentCard ? _card?.VisibleResultOrigin : null;
            if (origin.HasValue) _card?.Hide();
            ToastWindow.ShowNoteSaved(saved.Value!.Kind, origin);
            return;
        }

        if (!isCurrentCard) return;
        var error = saved.Error!;
        _card?.ShowNotice(SaveErrorMessage(error));
        if (error.Code == AccountErrorCode.SubscriptionRequired) ShowAccount();
    }

    /// <summary>
    /// 译图窗里的「保存到单词本」：原文取识别框里当前的文本（用户可能已经把 OCR 的错字改了），
    /// 译文用截图那趟已经算好的那句（<see cref="ImageNoteDraft.Create"/> 保证原文被改过时不会存错译文）。
    /// </summary>
    private void SaveScreenshotText(ImageNoteDraft draft)
    {
        if (draft.SourceText.Length == 0) return;
        if (_account is not { IsSignedIn: true } account)
        {
            _imageWindow?.ShowSaveError("先在账号里登录再保存");
            _tray?.ShowBalloon("Fast Translation", SignInToSave);
            ShowAccount();
            return;
        }

        _ = SaveScreenshotTextAsync(account, draft);
    }

    private async Task SaveScreenshotTextAsync(AccountCoordinator account, ImageNoteDraft draft)
    {
        var generation = account.SessionGeneration;
        var owner = _imageCoordinator;
        bool IsCurrent() => IsCurrentSession(account, generation) && ReferenceEquals(owner, _imageCoordinator);
        try
        {
            var saved = await account.SaveNoteAsync(
                NoteClassifier.Classify(draft.SourceText),
                draft.SourceText,
                draft.TargetText,
                draft.SourceLang,
                draft.TargetLang,
                draft.Model,
                ForegroundInfo.ProcessName(),
                CancellationToken.None);
            if (!IsCurrent()) return;
            if (saved.Succeeded)
            {
                _imageWindow?.MarkSaved();
                ToastWindow.ShowNoteSaved(saved.Value!.Kind);
                return;
            }

            var error = saved.Error!;
            ShowScreenshotSaveError(SaveErrorMessage(error));
            if (error.Code == AccountErrorCode.SubscriptionRequired) ShowAccount();
        }
        catch (Exception ex)
        {
            Trace($"save screenshot note: {ex}");
            if (IsCurrent()) ShowScreenshotSaveError(SaveFailed);
        }
    }

    private void ShowScreenshotSaveError(string message)
    {
        _imageWindow?.ShowSaveError(message);
        _tray?.ShowBalloon("Fast Translation", message);
    }

    private async Task SaveSpeechSelectionAsync(string text)
    {
        if (_account is not { IsSignedIn: true } account) return;
        var generation = account.SessionGeneration;
        try
        {
            // 字幕的局部选区没有逐词对齐的译文，直接存选中的片段，避免把整句误配进去。
            var saved = await account.SaveNoteAsync(NoteClassifier.Classify(text), text, string.Empty,
                "auto", "auto", string.Empty, "FastTranslation", CancellationToken.None);
            if (!IsCurrentSession(account, generation)) return;
            if (saved.Succeeded)
            {
                ToastWindow.ShowNoteSaved(saved.Value!.Kind);
            }
            else if (saved.Error!.Code == AccountErrorCode.SubscriptionRequired)
            {
                ToastWindow.Show(saved.Error.Display, "查看套餐", () => ShowPage(MainPageId.Plan));
            }
            else
            {
                ToastWindow.Show(saved.Error.Display);
            }
        }
        catch (Exception ex)
        {
            Trace($"save speech note: {ex}");
            if (IsCurrentSession(account, generation))
                ToastWindow.Show(SaveFailed);
        }
    }
}
