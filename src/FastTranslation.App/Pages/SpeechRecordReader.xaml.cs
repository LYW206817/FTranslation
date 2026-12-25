using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Pages;

/// <summary>逐句查看和复制。改名或删除必须明确确认，操作与打开它时的账号和记录绑定。</summary>
public sealed partial class SpeechRecordReader : UserControl
{
    private sealed record Passage(string Time, string Primary, string Secondary, bool IsMatch)
    {
        public Visibility SecondaryVisibility => Secondary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        internal string Text => Secondary.Length == 0 ? Primary : Secondary + Environment.NewLine + Primary;
    }

    private SpeechRecord? _record;
    private SpeechHistoryStore? _store;
    private string _query = "";
    private bool _delete;
    private Passage[] _passages = [];
    internal event Action<SpeechHistoryStore>? Changed;
    internal event Action? EditCancelled;
    internal bool IsEditing => ConfirmBar.Visibility == Visibility.Visible;

    public static readonly DependencyProperty SegmentCountProperty = DependencyProperty.Register(
        nameof(SegmentCount), typeof(string), typeof(SpeechRecordReader), new PropertyMetadata(""));

    public string SegmentCount
    {
        get => (string)GetValue(SegmentCountProperty);
        private set => SetValue(SegmentCountProperty, value);
    }

    public SpeechRecordReader() => InitializeComponent();

    internal void Clear()
    {
        _store = null;
        _record = null;
        _passages = [];
        _query = Title.Text = SegmentCount = "";
        Meta.DataContext = null;
        Paragraphs.ItemsSource = null;
        CloseEdit();
        Visibility = Visibility.Collapsed;
    }

    internal void Show(SpeechHistoryStore store, SpeechRecord record, string query)
    {
        Clear();
        Both.IsChecked = true;
        _store = store;
        _record = record;
        _query = query;
        Title.Text = record.Title;
        Meta.DataContext = new SpeechRecordItem(record.Summary());
        Visibility = Visibility.Visible;
        RenderText();
    }

    private void RenderText()
    {
        if (_record is null) return;
        var source = SourceOnly.IsChecked == true;
        var target = TargetOnly.IsChecked == true;
        CopyLabel.Text = source ? "复制原文" : target ? "复制译文" : "复制双语";
        _passages = _record.Lines.Select(line => ToPassage(line, source, target))
            .Where(p => p.Primary.Length > 0).ToArray();
        SegmentCount = $"{_passages.Length} 段";
        Paragraphs.ItemsSource = _passages;
        Copy.IsEnabled = _passages.Length > 0;
        Notify(Copy.IsEnabled ? "" : source ? "本次没有原文。" : "本次没有译文。");
        if (Copy.IsEnabled) Paragraphs.ScrollIntoView(_passages.FirstOrDefault(p => p.IsMatch) ?? _passages[0]);
    }

    private Passage ToPassage(SpeechHistoryLine line, bool source, bool target)
    {
        var (secondary, primary) = source ? new CaptionText("", line.Source.Trim())
            : target ? new CaptionText("", line.Target.Trim()) : line.Bilingual();
        if (primary.Length == 0) (primary, secondary) = (secondary, "");
        var match = _query.Length > 0 && (primary.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || secondary.Contains(_query, StringComparison.OrdinalIgnoreCase));
        return new(SpeechRecordItem.Clock(line.Offset), primary, secondary, match);
    }

    private void View_Checked(object sender, RoutedEventArgs e) => RenderText();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_passages.Length == 0) return;
        try
        {
            ClipboardService.SetText(string.Join(Environment.NewLine + Environment.NewLine, _passages.Select(p => p.Text)));
            Notify("已复制到剪贴板。");
        }
        catch (COMException) { Notify("剪贴板正被占用，请重试。"); }
    }

    private void Notify(string text)
    {
        Message.Text = text;
        Message.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenEdit(bool delete)
    {
        if (_record is null) return;
        Notify("");
        _delete = delete;
        Accept.Content = delete ? "删除" : "保存";
        Accept.SetResourceReference(ForegroundProperty, delete ? "DangerBrush" : "BrandTextBrush");
        TitleBar.Visibility = Visibility.Collapsed;
        ConfirmBar.Visibility = Visibility.Visible;
        TitleEdit.Visibility = delete ? Visibility.Collapsed : Visibility.Visible;
        Warning.Visibility = delete ? Visibility.Visible : Visibility.Collapsed;
        if (delete) Cancel.Focus();
        else
        {
            TitleEdit.Text = _record.Title;
            TitleEdit.Focus();
            TitleEdit.SelectAll();
        }
    }

    private void CloseEdit()
    {
        TitleEdit.Clear();
        ConfirmBar.IsEnabled = true;
        ConfirmBar.Visibility = Visibility.Collapsed;
        TitleBar.Visibility = Visibility.Visible;
        Notify("");
    }

    private async void Accept_Click(object sender, RoutedEventArgs e) => await ApplyEditAsync();

    private async Task ApplyEditAsync()
    {
        if (_store is not { } store || _record is not { } record || !ConfirmBar.IsEnabled) return;
        var title = TitleEdit.Text.Trim();
        if (!_delete && title.Length is 0 or > SpeechRecord.MaxTitleLength)
        {
            Notify("请输入 1 至 80 个字符的标题。");
            TitleEdit.Focus();
            return;
        }

        ConfirmBar.IsEnabled = false;
        var deleting = _delete;
        try
        {
            if (deleting) await store.DeleteAsync(record.Summary(), CancellationToken.None);
            else await store.RenameAsync(record.Summary(), title, CancellationToken.None);
            if (ReferenceEquals(_record, record)) Clear();
            Changed?.Invoke(store);
        }
        catch (Exception)
        {
            if (!ReferenceEquals(_record, record)) return;
            ConfirmBar.IsEnabled = true;
            Notify("修改失败，请检查本机文件和权限。");
        }
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e) => OpenEdit(true);
    private void RenameButton_Click(object sender, RoutedEventArgs e) => OpenEdit(false);
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelEdit();

    private void CancelEdit()
    {
        CloseEdit();
        (_delete ? DeleteButton : RenameButton).Focus();
        EditCancelled?.Invoke();
    }

    private async void TitleEdit_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await ApplyEditAsync();
    }

    private void SpeechRecordReader_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !IsEditing || !ConfirmBar.IsEnabled) return;
        CancelEdit();
        e.Handled = true;
    }
}
