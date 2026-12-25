using System.Windows;
using System.Windows.Controls;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Pages;

/// <summary>仅在可见时读取三条，离页、切换账号立即取消未完成的读取。</summary>
public sealed partial class RecentSpeechRecords : UserControl
{
    private SpeechHistoryStore? _store;
    private CancellationTokenSource? _loading;
    private bool _keep;
    internal event Action<SpeechRecordSummary?>? OpenRequested;

    public RecentSpeechRecords()
    {
        InitializeComponent();
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is true) await RefreshAsync();
            else InvalidateRecords();
        };
    }

    internal void UseSource(SpeechHistoryStore? store, bool keep)
    {
        InvalidateRecords();
        _store = store;
        _keep = keep;
        Privacy.Text = _keep ? "仅在本机保存文本" : "自动保存已关闭";
    }

    private void InvalidateRecords()
    {
        _loading?.Cancel();
        Rows.ItemsSource = null;
    }

    internal async Task RefreshAsync()
    {
        if (_store is null)
        {
            ShowEmpty("登录后查看本机记录", "每个账号的语音记录分开保存。");
            return;
        }
        using var request = _loading = new CancellationTokenSource();
        try
        {
            ShowEmpty("正在读取本机记录…", "");
            var result = await _store.FindAsync("", null, 3, request.Token);
            if (request.IsCancellationRequested) return;
            Rows.ItemsSource = result.Items.Select(item => new SpeechRecordItem(item)).ToArray();
            if (result.Items.Count > 0) Empty.Visibility = Visibility.Collapsed;
            else if (result.Unreadable > 0) ShowEmpty("暂时读不到语音记录", "请检查本机文件和权限。");
            else ShowEmpty("还没有语音记录", _keep ? "翻译结束后，原文和译文会保存在这里，不保存音频。" : "可在语音设置中开启自动保存。");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested) ShowEmpty("暂时读不到语音记录", "请检查本机存储空间和权限。");
        }
        finally
        {
            if (ReferenceEquals(_loading, request)) _loading = null;
        }
    }

    private void ShowEmpty(string title, string hint)
    {
        Rows.ItemsSource = null;
        EmptyTitle.Text = title;
        EmptyHint.Text = hint;
        Empty.Visibility = Visibility.Visible;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SpeechRecordItem item }) OpenRequested?.Invoke(item.Record);
    }

    private void AllButton_Click(object sender, RoutedEventArgs e) => OpenRequested?.Invoke(null);
}
