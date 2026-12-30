using System.Collections.ObjectModel;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FastTranslation.Core.Account;
using FastTranslation.Core.Notes;

namespace FastTranslation.App.Pages;

/// <summary>
/// 单词本的一层书架（单词 / 短语 / 语句）。三层书架就是同样的行按 <see cref="NoteKind"/>
/// 过滤，所以这是一个页面按不同书架构建三次；切换以前由 <c>NotesWindow</c> 用自己的按钮
/// 完成，现在归侧边栏管。
///
/// 所有变更都发给服务端——没有本地副本。详情面板可以给条目改分类、加批注，并按复习
/// 窗口用的同一套四档评分（设计 D12）。
/// </summary>
public partial class NotesPage : UserControl
{
    private readonly AccountCoordinator _account;
    private readonly NoteKind _shelf;
    private readonly ObservableCollection<Note> _items = new();
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(320) };

    private Note? _selected;
    private bool _demo;
    private bool _loading;
    private bool _reloadAfterWrites;
    private bool _refreshFailed;
    private readonly long _ownerGeneration;
    private readonly HashSet<Guid> _writing = [];
    private long _selectionVersion;
    private bool _replacingRow;
    private bool IsCurrentAccount => _ownerGeneration == _account.SessionGeneration;
    private bool _suppressKindChange;
    private bool _subscribed;
    private CancellationTokenSource? _loadCts;
    private string _search = string.Empty;
    private int _total;

    /// <summary>用户要求打开复习窗口时触发；它复习整个队列，而不是这一行。</summary>
    public event Action? ReviewRequested;

    public NotesPage(AccountCoordinator account, NoteKind shelf)
    {
        InitializeComponent();
        _account = account;
        _ownerGeneration = account.SessionGeneration;
        _shelf = shelf;
        NotesList.ItemsSource = _items;
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _search = SearchBox.Text.Trim();
            _ = LoadAsync();
        };
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) Activate(); else Deactivate(); };
        Unloaded += (_, _) => Deactivate();
    }

    private void Activate()
    {
        if (!_subscribed)
        {
            _account.Changed += OnAccountChanged;
            _subscribed = true;
        }
    }

    internal void Detach()
    {
        _searchTimer.Stop();
        Deactivate();
        _reloadAfterWrites = false;
    }

    private void Deactivate()
    {
        if (_subscribed)
        {
            _account.Changed -= OnAccountChanged;
            _subscribed = false;
        }
        _loadCts?.Cancel();
    }

    /// <summary>公开出去，好让 App 在结果卡保存后刷新当前可见的书架。</summary>
    public void Reload() => _ = LoadAsync();

    /// <summary>
    /// QA 截图用：喂一条演示词条。词典卡在单词本里的排版无法靠空列表核对，
    /// 又不该为了截图去注册账号/升级套餐，所以只在这个入口绕过服务端。
    /// </summary>
    internal void ShowDemo(Note note)
    {
        _demo = true;
        _loadCts?.Cancel();
        _items.Clear();
        _items.Add(note);
        _total = 1;
        EmptyText.Visibility = Visibility.Collapsed;
        NotesList.SelectedItem = note;
        Render();
    }

    private void OnAccountChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (!_account.IsSignedIn) Render();
    });

    private async Task LoadAsync()
    {
        if (_demo || !IsCurrentAccount) return; // 截图演示数据不会被真实列表覆盖
        if (_writing.Count > 0)
        {
            _reloadAfterWrites = true;
            return;
        }
        _reloadAfterWrites = false;
        _loadCts?.Cancel();
        if (!_account.IsSignedIn)
        {
            _items.Clear();
            _total = 0;
            Render();
            DetailStatus.Text = string.Empty;
            return;
        }

        using var cts = new CancellationTokenSource();
        _loadCts = cts;
        _loading = true;
        Render();
        try
        {
            var page = await _account.ListNotesAsync(_shelf, _search, 200, 0, cts.Token);
            if (cts.IsCancellationRequested || _demo || !IsCurrentAccount) return;
            ApplyNotesPage(page);
        }
        catch (OperationCanceledException) { /* 已换页或发起了更新的查询。 */ }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || !IsCurrentAccount) return;
            System.Diagnostics.Debug.WriteLine("notes load: " + ex);
            _refreshFailed = true;
            EmptyText.Text = "加载失败，稍后再试一次。";
        }
        finally
        {
            // 新搜索接管了加载指示；旧请求结束时不能再替它收起占位。
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                _loading = false;
                if (IsCurrentAccount) Render();
            }
        }
    }

    private void ApplyNotesPage(AccountApiResult<NotePage> page)
    {
        _refreshFailed = !page.Succeeded;
        if (!page.Succeeded)
        {
            EmptyText.Text = page.Error!.Display;
            return;
        }

        var notes = page.Value!;
        ReplaceList(notes.Items);
        _total = notes.Total;
        EmptyText.Text = string.IsNullOrEmpty(_search)
            ? "这一栏还是空的。翻译时点结果卡上的「保存」就会出现在这里。"
            : "没有匹配「" + _search + "」的条目。";
    }

    private void ReplaceList(IReadOnlyList<Note> rows)
    {
        // 刷新回来的对象已换过。同一条记录按 Id 重新选中，未提交的输入和光标仍归当前编辑器。
        var selected = _selected;
        var current = rows.FirstOrDefault(row => row.Id == selected?.Id);
        _replacingRow = true;
        try
        {
            _items.Clear();
            foreach (var row in rows) _items.Add(row);
            _selected = current;
            NotesList.SelectedItem = current;
            if (current is null) _selectionVersion++;
            else ShowDetail(current, keepDraft: NoteBox.Text != selected!.Annotation);
        }
        finally
        {
            _replacingRow = false;
        }
    }

    private void Render()
    {
        Headline.Text = NoteKinds.Display(_shelf) + "本" + (_account.IsSignedIn ? string.Empty : "(未登录)");
        CountLabel.Text = _total > 0 ? "共 " + _total + " 条" : string.Empty;
        if (_refreshFailed && _items.Count > 0) CountLabel.Text += " · 刷新失败，仍显示上次结果";
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_loading && _items.Count == 0) EmptyText.Text = "正在加载…";
        if (!_account.IsSignedIn && !_demo)
        {
            EmptyText.Text = "先登录账号，保存的单词就能跨设备同步。";
            EmptyText.Visibility = Visibility.Visible;
        }

        DetailEmpty.Visibility = _selected is null ? Visibility.Visible : Visibility.Collapsed;
        DetailPanel.Visibility = _selected is null ? Visibility.Collapsed : Visibility.Visible;
        var canWrite = IsCurrentAccount && _account.IsSignedIn && _selected is { } note && !_writing.Contains(note.Id);
        SetGradeEnabled(canWrite);
        KindCombo.IsEnabled = SaveNoteButton.IsEnabled = DeleteButton.IsEnabled = canWrite;
    }

    private void ShowDetail(Note note, bool keepDraft = false)
    {
        DetailSource.Text = note.SourceText;
        DetailTarget.Text = note.TargetText;
        var dictionaryText = note.Dictionary?.ToDisplayText() ?? string.Empty;
        DetailDictionary.Text = dictionaryText;
        DetailDictionary.Visibility = dictionaryText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DetailDictionaryLabel.Visibility = DetailDictionary.Visibility;
        DetailOrigin.Text = note.OriginLine + (string.IsNullOrWhiteSpace(note.Model) ? string.Empty : " · " + note.Model);
        if (!keepDraft)
        {
            NoteBox.Text = note.Annotation;
            DetailStatus.Text = string.Empty;
        }

        // 评分行同时兼作排程预览：上次是什么时候、下次什么时候回来
        GradeLine.Text = note.GradeDisplay + " · " + note.DueLine;

        SetKind(note);
    }

    private void SetKind(Note note)
    {
        _suppressKindChange = true;
        try
        {
            KindCombo.SelectedIndex = note.Kind switch
            {
                NoteKind.Word => 0,
                NoteKind.Phrase => 1,
                _ => 2,
            };
        }
        finally
        {
            _suppressKindChange = false;
        }
    }

    private void SetGradeEnabled(bool enabled)
    {
        ForgotButton.IsEnabled = enabled;
        FuzzyButton.IsEnabled = enabled;
        FamiliarButton.IsEnabled = enabled;
        KnownButton.IsEnabled = enabled;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        // 输入会不断重发查询；计时器把节奏压到每 320 ms 一次，而不是每个键一次
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void Refresh_Click(object _, RoutedEventArgs e) => _ = LoadAsync();

    private void Review_Click(object _, RoutedEventArgs e) => ReviewRequested?.Invoke();

    private void Notes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_replacingRow) return;
        _selectionVersion++;
        _selected = NotesList.SelectedItem as Note;
        if (_selected is not null) ShowDetail(_selected);
        Render();
    }

    /// <summary>
    /// 在详情面板里评分是「顺手标一下」的路径（设计 D12）。它就地修补那一行而不是重载
    /// 列表：重载会丢掉选中项，还会滚回顶部。
    /// </summary>
    private async void Grade_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } note || sender is not Button { Tag: string wire }) return;
        if (!ReviewSchedule.TryParseGrade(wire, out var grade)) return;
        await UpdateRowAsync(note, () => _account.GradeNoteAsync(note.Id, grade, CancellationToken.None),
            "打分没成功，稍后再试一次。");
    }

    private async void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressKindChange || _selected is not { } note) return;
        var wire = (KindCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!NoteKinds.TryParse(wire, out var kind) || kind == note.Kind) return;
        await UpdateRowAsync(note, () => _account.UpdateNoteAsync(note.Id, kind, null, CancellationToken.None),
            "改分类没成功，稍后再试一次。");
    }

    private async void SaveNote_Click(object _, RoutedEventArgs e)
    {
        if (_selected is not { } note) return;
        var draft = NoteBox.Text.Trim();
        if (draft.Length > NoteLimits.MaxAnnotationLength)
        {
            DetailStatus.Text = $"备注最多 {NoteLimits.MaxAnnotationLength} 个字符，请缩短后保存。";
            return;
        }
        await UpdateRowAsync(note, () => _account.UpdateNoteAsync(note.Id, null, draft, CancellationToken.None),
            "备注保存失败，请稍后再试。", draft);
    }

    // 写前拿到的列表快照不能覆盖写回结果。写入期间的刷新和搜索合并为最后一次查询。
    private bool BeginWrite(Note note)
    {
        if (!IsCurrentAccount || !_writing.Add(note.Id)) return false;
        if (_loadCts is not null)
        {
            _reloadAfterWrites = true;
            _loadCts.Cancel();
        }
        Render();
        return true;
    }

    private void EndWrite(Note note)
    {
        _writing.Remove(note.Id);
        if (!IsCurrentAccount) return;
        Render();
        if (_reloadAfterWrites && _writing.Count == 0 && IsVisible) _ = LoadAsync();
    }

    // 只锁正在写入的那一行。用户仍可选别的行，旧回执不得抢选中项或覆盖新草稿。
    private async Task UpdateRowAsync(Note note, Func<Task<AccountApiResult<Note>>> update,
        string failure, string? savedDraft = null)
    {
        if (!BeginWrite(note)) return;
        var selection = _selectionVersion;
        try
        {
            var result = await update();
            if (!IsCurrentAccount) return;
            if (!result.Succeeded || result.Value is not { } updated || updated.Id != note.Id)
            {
                ShowWriteError(note, selection, result.Error?.Display ?? failure);
                return;
            }
            if (updated.Kind != _shelf) RemoveRow(note);
            else ReplaceRow(note, updated);
            if (selection == _selectionVersion && ReferenceEquals(_selected, updated) && savedDraft is not null)
                DetailStatus.Text = NoteBox.Text.Trim() == savedDraft && updated.Annotation == savedDraft
                    ? "备注已保存。" : "当前修改尚未保存。";
        }
        catch (Exception)
        {
            ShowWriteError(note, selection, failure);
        }
        finally
        {
            EndWrite(note);
        }
    }

    private void ShowWriteError(Note note, long selection, string message)
    {
        if (!IsCurrentAccount || selection != _selectionVersion || !ReferenceEquals(_selected, note)) return;
        SetKind(note);
        DetailStatus.Text = message;
    }

    private async void Delete_Click(object _, RoutedEventArgs e)
    {
        if (!IsCurrentAccount || _selected is not { } note) return;
        var selection = _selectionVersion;
        var excerpt = note.SourceText.Length > 24 ? note.SourceText[..24] + "…" : note.SourceText;
        if (!NoticeWindow.Confirm(Window.GetWindow(this), "删除这条记录",
                $"删除「{excerpt}」后无法恢复，也不会再进入复习队列。")) return;
        // 确认窗会泵送 Dispatcher，确认期间账号或列表都可能已经变化。
        if (!ReferenceEquals(_selected, note) || !BeginWrite(note)) return;
        try
        {
            var result = await _account.DeleteNoteAsync(note.Id, CancellationToken.None);
            if (!IsCurrentAccount) return;
            if (result.Succeeded) RemoveRow(note);
            else ShowWriteError(note, selection, result.Error!.Display);
        }
        catch (Exception)
        {
            ShowWriteError(note, selection, "删除没成功，请稍后再试。");
        }
        finally
        {
            EndWrite(note);
        }
    }

    private void RemoveRow(Note original)
    {
        if (!_items.Any(item => ReferenceEquals(item, original))) return;
        _items.Remove(original);
        _total = Math.Max(0, _total - 1);
    }

    private void ReplaceRow(Note original, Note updated)
    {
        var index = _items.IndexOf(original);
        if (index < 0 || !ReferenceEquals(_items[index], original)) return;
        // ObservableCollection 替换选中行时 WPF 会先清空选择，再次触发详情装载。
        // 这里只改服务端返回的排程，备注框继续保留等待期间的输入和光标。
        _replacingRow = true;
        try
        {
            _items[index] = updated;
            if (!ReferenceEquals(_selected, original)) return;
            _selected = updated;
            NotesList.SelectedItem = updated;
            GradeLine.Text = updated.GradeDisplay + " · " + updated.DueLine;
            DetailStatus.Text = string.Empty;
        }
        finally
        {
            _replacingRow = false;
        }
    }
}
