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
    private bool _grading;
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
        if (_demo) return; // 截图演示数据不会被真实列表覆盖
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        if (!_account.IsSignedIn)
        {
            _items.Clear();
            _total = 0;
            Render();
            DetailStatus.Text = string.Empty;
            return;
        }

        _loading = true;
        Render();
        try
        {
            var page = await _account.ListNotesAsync(_shelf, _search, 200, 0, cts.Token);
            if (cts.IsCancellationRequested || _demo) return;
            ApplyNotesPage(page);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("notes load: " + ex);
            _total = 0;
            EmptyText.Text = "加载失败，稍后再试一次。";
        }
        finally
        {
            // 新搜索接管了加载指示；旧请求结束时不能再替它收起占位。
            if (!cts.IsCancellationRequested)
            {
                _loading = false;
                Render();
            }
        }
    }

    private void ApplyNotesPage(AccountApiResult<NotePage> page)
    {
        _items.Clear();
        if (!page.Succeeded)
        {
            _total = 0;
            EmptyText.Text = page.Error!.Display;
            return;
        }

        var notes = page.Value!;
        foreach (var note in notes.Items) _items.Add(note);
        _total = notes.Total;
        EmptyText.Text = string.IsNullOrEmpty(_search)
            ? "这一栏还是空的。翻译时点结果卡上的「保存」就会出现在这里。"
            : "没有匹配「" + _search + "」的条目。";
    }

    private void Render()
    {
        Headline.Text = NoteKinds.Display(_shelf) + "本" + (_account.IsSignedIn ? string.Empty : "(未登录)");
        CountLabel.Text = _total > 0 ? "共 " + _total + " 条" : string.Empty;
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_loading && _items.Count == 0) EmptyText.Text = "正在加载…";
        if (!_account.IsSignedIn && !_demo)
        {
            EmptyText.Text = "先登录账号，保存的单词就能跨设备同步。";
            EmptyText.Visibility = Visibility.Visible;
        }

        DetailEmpty.Visibility = _selected is null ? Visibility.Visible : Visibility.Collapsed;
        DetailPanel.Visibility = _selected is null ? Visibility.Collapsed : Visibility.Visible;
        var canGrade = _selected is not null && _account.IsSignedIn && !_grading;
        SetGradeEnabled(canGrade);
    }

    private void ShowDetail(Note note)
    {
        DetailSource.Text = note.SourceText;
        DetailTarget.Text = note.TargetText;
        var dictionaryText = note.Dictionary?.ToDisplayText() ?? string.Empty;
        DetailDictionary.Text = dictionaryText;
        DetailDictionary.Visibility = dictionaryText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DetailDictionaryLabel.Visibility = DetailDictionary.Visibility;
        DetailOrigin.Text = note.OriginLine + (string.IsNullOrWhiteSpace(note.Model) ? string.Empty : " · " + note.Model);
        NoteBox.Text = note.Annotation;
        DetailStatus.Text = string.Empty;

        // 评分行同时兼作排程预览：上次是什么时候、下次什么时候回来
        GradeLine.Text = note.GradeDisplay + " · " + note.DueLine;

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
        if (_selected is null || _grading) return;
        if (sender is not Button { Tag: string wire }) return;
        if (!ReviewSchedule.TryParseGrade(wire, out var grade)) return;

        _grading = true;
        SetGradeEnabled(false);
        try
        {
            var result = await _account.GradeNoteAsync(_selected.Id, grade, CancellationToken.None);
            if (result.Succeeded && result.Value is { } updated)
            {
                ReplaceRow(updated);
                ShowDetail(updated);
            }
            else
            {
                GradeLine.Text = "打分没成功，稍后再试一次";
            }
        }
        catch (Exception)
        {
            GradeLine.Text = "打分没成功，稍后再试一次";
        }
        finally
        {
            _grading = false;
            Render();
        }
    }

    private async void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressKindChange || _selected is not { } note) return;
        var wire = (KindCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!NoteKinds.TryParse(wire, out var kind) || kind == note.Kind) return;

        try
        {
            var result = await _account.UpdateNoteAsync(note.Id, kind, null, CancellationToken.None);
            if (!result.Succeeded)
            {
                DetailStatus.Text = result.Error!.Display;
                ShowDetail(note); // 把下拉框弹回服务端仍然保留的值
                return;
            }
            DetailStatus.Text = "已改到" + NoteKinds.Display(kind) + "本。";
            // 改分类可能把行移出当前书架，所以这里要重载而不是就地修补
            _selected = null;
            await LoadAsync();
        }
        catch (Exception)
        {
            DetailStatus.Text = "改分类没成功，稍后再试一次。";
            ShowDetail(note);
        }
    }
    private async void SaveNote_Click(object _, RoutedEventArgs e)
    {
        if (_selected is not { } note) return;
        SaveNoteButton.IsEnabled = false;
        try
        {
            var result = await _account.UpdateNoteAsync(note.Id, null, NoteBox.Text.Trim(), CancellationToken.None);
            DetailStatus.Text = result.Succeeded ? "备注已保存。" : result.Error!.Display;
            if (result.Succeeded) ReplaceRow(result.Value!);
        }
        catch (Exception)
        {
            DetailStatus.Text = "备注保存失败，请稍后再试。";
        }
        finally
        {
            SaveNoteButton.IsEnabled = true;
        }
    }

    private async void Delete_Click(object _, RoutedEventArgs e)
    {
        if (_selected is not { } note) return;
        // v143：删除不可撤销，先确认。原文可能很长，确认框里只放前 24 个字。
        var excerpt = note.SourceText.Length > 24 ? note.SourceText[..24] + "…" : note.SourceText;
        if (!NoticeWindow.Confirm(Window.GetWindow(this), "删除这条记录",
                $"删除「{excerpt}」后无法恢复，也不会再进入复习队列。"))
        {
            return;
        }
        DeleteButton.IsEnabled = false;
        try
        {
            var result = await _account.DeleteNoteAsync(note.Id, CancellationToken.None);
            if (!result.Succeeded)
            {
                DetailStatus.Text = result.Error!.Display;
                return;
            }
            _selected = null;
            _items.Remove(note);
            _total = Math.Max(0, _total - 1);
            Render();
        }
        catch (Exception)
        {
            DetailStatus.Text = "删除没成功，请稍后再试。";
        }
        finally
        {
            DeleteButton.IsEnabled = true;
        }
    }

    /// <summary>就地修补一行，这样编辑一条笔记不用重载整个页面。</summary>
    private void ReplaceRow(Note updated)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Id != updated.Id) continue;
            _items[i] = updated;
            NotesList.SelectedItem = updated;
            return;
        }
    }
}
