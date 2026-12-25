using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using FastTranslation.Core;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Pages;

/// <summary>按本机账号读取会话列表，搜索不经过翻译服务。隐藏、切号或换选时撤销旧读取。</summary>
public sealed partial class SpeechHistoryPage : UserControl
{
    private const int PageSize = 30;
    private readonly Func<AppSettings> _settings;
    private SpeechHistoryStore? _store;
    private CancellationTokenSource? _listing;
    private CancellationTokenSource? _reading;
    private Guid? _preferred;
    private readonly Stack<SpeechHistoryCursor> _pages = new();
    private SpeechHistoryCursor? _next;
    private bool _binding;
    private bool _dirty = true;
    private string _query = "";
    internal event Action? SpeechRequested;
    internal event Action? BackRequested;
    internal event Action? RecordsChanged;

    public SpeechHistoryPage(Func<AppSettings> settings, SettingsService settingsService, AccountCoordinator account)
    {
        InitializeComponent();
        _settings = settings;
        Launcher.Bind(this, settings, settingsService, account, horizontal: true);
        Launcher.StartRequested += () => SpeechRequested?.Invoke();
        Reader.Changed += Reader_Changed;
        Reader.EditCancelled += async () => await RefreshAsync();
        // 目录按整窗宽度布局。收放侧栏时只给正文腾空间，不让每个标题和摘要跟着反复重排。
        SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged || Window.GetWindow(this) is not { ActualWidth: > 0 } shell) return;
            var width = new GridLength(Math.Floor(shell.ActualWidth * 0.28));
            if (SessionColumn.Width != width) SessionColumn.Width = width;
        };
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is true) await RefreshAsync();
            else
            {
                ResetList();
                _dirty = true;
            }
        };
    }

    internal void UseSource(SpeechHistoryStore? store)
    {
        if (!ReferenceEquals(_store, store))
        {
            ResetList();
            _store = store;
            Prepare(null);
        }
        _dirty = true;
    }

    internal void Prepare(SpeechRecordSummary? record)
    {
        _binding = true;
        Query.Clear();
        _binding = false;
        _preferred = record?.Id;
        _pages.Clear();
        _query = "";
        _dirty = true;
    }

    internal async Task RefreshAsync()
    {
        if (!IsVisible || !_dirty) return;
        Privacy.Text = _settings().IsSpeechHistoryEnabled ? "仅在本机保存文本，不保存音频" : "自动保存已关闭";
        if (Reader.IsEditing) return;
        await LoadListAsync(_preferred);
    }

    private void ResetList()
    {
        _listing?.Cancel();
        _reading?.Cancel();
        _next = null;
        _binding = true;
        RecordCount.Text = "";
        Sessions.ItemsSource = null;
        _binding = false;
        Reader.Clear();
        PagesBar.Visibility = Visibility.Collapsed;
        Hint("");
        Empty("还没有语音记录", "");
    }

    private async void Reader_Changed(SpeechHistoryStore store)
    {
        if (!ReferenceEquals(_store, store)) return;
        RecordsChanged?.Invoke();
        _dirty = true;
        await RefreshAsync();
    }

    private async Task LoadListAsync(Guid? preferred = null, bool debounce = false)
    {
        _dirty = false;
        ResetList();
        if (_store is not { } store)
        {
            Empty("登录后查看语音记录", "每个账号的记录分开保存。");
            return;
        }
        _query = Query.Text.Trim();
        Empty("正在读取本机记录…", "");
        using var request = _listing = new CancellationTokenSource();
        try
        {
            if (debounce) await Task.Delay(240, request.Token);
            // 末页最后一条被删除或改名后不再匹配时，回退到仍有结果的最近一页。
            SpeechHistoryResult result;
            do
            {
                SpeechHistoryCursor? after = _pages.TryPeek(out var cursor) ? cursor : null;
                result = await store.FindAsync(_query, after, PageSize, request.Token);
                if (request.IsCancellationRequested) return;
            }
            while (result.Items.Count == 0 && _pages.TryPop(out _));
            BindList(result, preferred);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested) Empty("暂时读不到本机记录", "请检查文件权限后重新进入语音记录。");
        }
        finally
        {
            if (ReferenceEquals(_listing, request)) _listing = null;
        }
    }

    private void BindList(SpeechHistoryResult result, Guid? preferred)
    {
        Hint(result.Unreadable > 0 ? "已跳过无法读取的本机记录。" : "");
        var items = result.Items.Select(r => new SpeechRecordItem(r)).ToArray();
        if (items.Length == 0)
        {
            if (_query.Length > 0) Empty("没有匹配的记录", "试试标题、原文或译文中的其他关键词。");
            else if (result.Unreadable > 0) Empty("暂时读不到记录", "请检查本机文件和权限。");
            else Empty("还没有语音记录", _settings().IsSpeechHistoryEnabled
                ? "翻译结束后，可以在这里逐句查看原文和译文。" : "可在语音设置中开启自动保存。");
            return;
        }
        var hasPages = result.HasMore || _pages.Count > 0;
        RecordCount.Text = hasPages ? $"本页 {items.Length} 条" : $"{items.Length} 条";
        var view = new ListCollectionView(items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SpeechRecordItem.Day)));
        Sessions.ItemsSource = view;
        Sessions.SelectedItem = items.FirstOrDefault(r => r.Record.Id == preferred) ?? items[0];
        Sessions.ScrollIntoView(Sessions.SelectedItem);
        _next = result.Next;
        OlderNext.IsEnabled = _next.HasValue;
        OlderBack.IsEnabled = _pages.Count > 0;
        PageNumber.Text = $"第 {_pages.Count + 1} 页";
        PagesBar.Visibility = hasPages ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Sessions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_binding || _store is not { } store || Sessions.SelectedItem is not SpeechRecordItem item) return;
        // 在开始解密前即记住选择，旧改名或删除完成时不能抢走刚点选的记录。
        _preferred = item.Record.Id;
        _reading?.Cancel();
        using var request = _reading = new CancellationTokenSource();
        Reader.Clear();
        Empty("正在打开记录…", "");
        try
        {
            var record = await store.ReadAsync(item.Record, request.Token);
            if (request.IsCancellationRequested) return;
            Reader.Show(store, record, _query);
            Blank.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested) Empty("无法打开这条记录", "文件可能已经移动或被删除。");
        }
        finally
        {
            if (ReferenceEquals(_reading, request)) _reading = null;
        }
    }

    private void Empty(string title, string detail)
    {
        Blank.Visibility = Visibility.Visible;
        EmptyTitle.Text = title;
        EmptyDetail.Text = detail;
    }

    private void Hint(string message)
    {
        ListHint.Text = message;
        ListHint.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Query_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = Query.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        ClearQuery.Visibility = Query.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_binding) return;
        _pages.Clear();
        _preferred = null;
        await LoadListAsync(debounce: Query.Text.Length > 0);
    }

    private async void Query_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _listing is null) return;
        e.Handled = true;
        await LoadListAsync();
    }

    private void SpeechHistoryPage_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Query.Text.Length == 0) return;
        e.Handled = true;
        Query.Clear();
        Query.Focus();
    }

    private void ClearQuery_Click(object sender, RoutedEventArgs e)
    {
        Query.Clear();
        Query.Focus();
    }

    private async void OlderBack_Click(object sender, RoutedEventArgs e)
    {
        if (!_pages.TryPop(out _)) return;
        await LoadListAsync();
    }

    private async void OlderNext_Click(object sender, RoutedEventArgs e)
    {
        if (_next is not { } next) return;
        _pages.Push(next);
        await LoadListAsync();
    }

    private void SpeechButton_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
}
