using System.Windows;
using System.Windows.Threading;
using FastTranslation.App.Pages;
using FastTranslation.Core;
using FastTranslation.Core.Documents;
using FastTranslation.Core.Lexicon;
using FastTranslation.Core.Notes;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class App
{
    private const int DefaultProbeDelayMs = 1800;
    private const string SampleLines = "快速的棕色狐狸跳过了懒狗。\nThe quick brown fox jumps over the lazy dog.";
    private const string SampleCaptureText = SampleLines + "\n请把这句话翻译成英文，谢谢。";

    private bool TryOpenUiProbe()
    {
        // QA 钩子仍优先于真实登录墙以便截图探针停在任意指定页。
        var uitest = Environment.GetEnvironmentVariable("FT_UITEST");
        if (uitest is "auth-dialog" or "auth-register" or "auth-reset")
        {
            _startupResolved = true;
            ShowAuthWindow(uitest switch
            {
                "auth-register" => AuthPanelMode.Register,
                "auth-reset" => AuthPanelMode.Reset,
                _ => AuthPanelMode.Login,
            });
            return true;
        }
        if (uitest is null) return false;

        _startupResolved = true;
        EnsureMainWindow().Show();
        _ = RestoreAccountAsync();
        ApplyUiTestHook(uitest);
        return true;
    }

    // 探针需要首帧布局完成后的真实控件。同步导航会得到空内容区；进入模态窗口前先停表，避免重入。
    private static void ScheduleUiProbe(EventHandler probe, int delayMs = DefaultProbeDelayMs)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        timer.Tick += (sender, args) =>
        {
            timer.Stop();
            probe(sender, args);
        };
        timer.Start();
    }

    private void ApplyUiTestHook(string uitest)
    {
        if (uitest.StartsWith("page-", StringComparison.OrdinalIgnoreCase))
        {
            var target = Enum.TryParse<MainPageId>(uitest[5..], ignoreCase: true, out var id) ? id : MainPageId.Home;
            ScheduleUiProbe((_, _) => ShowPage(target));
            return;
        }

        EventHandler? probe = uitest switch
        {
            "caret" => (_, _) => ProbeCaret(),
            "hittest" => (_, _) => ProbeHitTest(),
            "dropdown" => (_, _) => ProbeDropdown(),
            "overlays" => (_, _) => ProbeOverlays(),
            "overlays-fallback" => (_, _) => ProbeFallback(),
            "notice-confirm" => (_, _) => ProbeConfirm(),
            "notice" or "notice-settings" or "notice-link" => (_, _) => ProbeNotice(uitest),
            "live-dark" => (_, _) => ApplyAppearance(ThemePalette.DarkSetting, ThemePalette.ElectroSetting),
            "wordcard" => async (_, _) => await ProbeWordCardAsync(),
            "translate" => async (_, _) => await ProbeTranslationAsync(),
            "nav" => async (_, _) => await ProbeNavigationAsync(),
            "image-result" or "image-saved" or "image-loading" or "image-partial" => (_, _) => ProbeImage(uitest),
            "notice-then-result" => (_, _) => ProbeNoticeThenResult(),
            "document" or "document-progress" or "document-done" or "document-failed" => (_, _) => ProbeDocument(uitest),
            "speech" or "speech-window" or "speech-window-failed" or "speech-window-paused"
                or "speech-window-untranslated" => (_, _) => ProbeSpeech(uitest),
            "notes-demo" => (_, _) => ProbeNotes(),
            "toast" or "toast-action" => (_, _) => ProbeToast(uitest),
            _ => null,
        };
        if (probe is null) return;
        ScheduleUiProbe(probe, ProbeDelay(uitest));

        // 通知必须归属于发起检查的设置页，不能等弹窗已经出现才切页。
        if (uitest == "notice-settings") _ = Dispatcher.BeginInvoke(new Action(ShowSettings));
    }

    private static int ProbeDelay(string uitest) => uitest switch
    {
        "live-dark" or "notice-settings" => 2600,
        "wordcard" => 1500,
        "nav" => 2500,
        "translate" when int.TryParse(Environment.GetEnvironmentVariable("FT_UITEST_DELAY"), out var ms) && ms > 0 => ms,
        _ => DefaultProbeDelayMs,
    };

    private void ProbeCaret()
    {
        try
        {
            var box = _mainWindow?.PageHome.InputBox;
            if (box is null) return;
            box.Focus();
            System.Windows.Input.Keyboard.Focus(box);
            var rect = box.GetRectFromCharacterIndex(0);
            var hint = _mainWindow?.PageHome.FindName("InputHint") as System.Windows.Controls.TextBlock;
            var hx = hint is null ? -1 : hint.PointToScreen(new Point(0, 0)).X;
            var hy = hint is null ? -1 : hint.PointToScreen(new Point(0, 0)).Y;
            var bx = box.PointToScreen(new Point(0, 0));
            var log = string.Format("caret idx0: x={0:F1} y={1:F1} h={2:F1} fontsize={3} padding={4} | boxAbs={5:F0},{6:F0} | hintAbs={7:F0},{8:F0} hintFs={9} margin={10}",
                rect.X, rect.Y, rect.Height, box.FontSize, box.Padding, bx.X, bx.Y, hx, hy,
                hint is null ? -1 : hint.FontSize, hint is null ? "null" : hint.Margin.ToString());
            System.IO.File.AppendAllText(System.IO.Path.GetTempPath() + "ft-uitest-errors.log", log);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"uitest: {ex}"); }
    }

    private void ProbeHitTest()
    {
        try
        {
            var combo = _mainWindow?.PageHome.TargetCombo;
            if (combo is null) return;
            combo.UpdateLayout();
            var pt = new Point(combo.ActualWidth * 0.5, combo.ActualHeight * 0.5);
            var hit = combo.InputHitTest(pt) as System.Windows.Media.Visual;
            var desc = hit?.ToString() ?? "(null)";
            var depth = 0;
            var walker = hit;
            while (walker is not null && depth < 6)
            {
                desc += " <- " + walker.GetType().Name;
                walker = System.Windows.Media.VisualTreeHelper.GetParent(walker) as System.Windows.Media.Visual;
                depth++;
            }
            System.IO.File.AppendAllText(System.IO.Path.GetTempPath() + "ft-uitest-errors.log",
                $"InputHitTest({pt}): {desc}\n");

            var toggle = combo.Template?.FindName("PART_Toggle", combo) as System.Windows.Controls.Primitives.ToggleButton;
            var tlog = toggle is null
                ? "toggle NOT FOUND in template"
                : $"toggle size={toggle.ActualWidth}x{toggle.ActualHeight} visible={toggle.IsVisible} hittest={toggle.IsHitTestVisible}";
            System.IO.File.AppendAllText(System.IO.Path.GetTempPath() + "ft-uitest-errors.log", tlog + "\n");
            if (toggle?.Parent is System.Windows.Controls.Grid g)
            {
                foreach (dynamic c in g.Children)
                {
                    System.IO.File.AppendAllText(System.IO.Path.GetTempPath() + "ft-uitest-errors.log",
                        $"  gridchild {c.GetType().Name}: {c.ActualWidth}x{c.ActualHeight} hit={c.IsHitTestVisible}\n");
                }
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"uitest: {ex}"); }
    }

    private void ProbeDropdown()
    {
        try { _mainWindow?.PageHome.TargetCombo.IsDropDownOpen = true; }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"uitest: {ex}"); }
    }

    private void ProbeOverlays()
    {
        try
        {
            _toolbar?.ShowAt(CapturedSelection.Empty(new ScreenPoint(200, 180)));
            // 走 presenter，而不是直接调卡片：保存处理读的是
            // _lastResult/_lastSelection，只有 ShowCard() 才会记录它们
            ShowCard(new Core.TranslationResult(
                "the quick brown fox jumps over the lazy dog and keeps running",
                "那只敏捷的棕色狐狸跳过了那只懒惰的狗，然后继续在草地上奔跑。",
                "auto", "Chinese", "qwen-mt-flash", 531, false),
                CapturedSelection.Empty(new ScreenPoint(200, 260)));
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"uitest: {ex}"); }
    }

    private void ProbeFallback()
    {
        try
        {
            ShowCard(new Core.TranslationResult(
                "the quick brown fox jumps over the lazy dog",
                "那只敏捷的棕色狐狸跳过了那只懒惰的狗。",
                "auto", "Chinese", "qwen-mt-flash", 486, false)
            {
                Usage = new Core.TokenUsage(56, 9),
                Notice = "本月额度已用完，这次用了你自己的 Key",
            },
                CapturedSelection.Empty(new ScreenPoint(200, 260)));
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"uitest: {ex}"); }
    }

    private void ProbeConfirm()
    {
        _ = Dispatcher.BeginInvoke(() => NoticeWindow.Confirm(_mainWindow,
            "确认操作", "这是一个带「取消」与「继续」的提示窗口，只用来核对按钮形态与归属窗口。"));
    }

    private void ProbeNotice(string uitest)
    {
        try
        {
            var notice = uitest != "notice-link"
                ? UpdateCheckNotice.UpToDate(new Core.ReleaseVersion(1, 2, 0, 0))
                : UpdateCheckNotice.Failed(UpdateChannel.ReleasesPageUrl);
            _ = Dispatcher.BeginInvoke(() =>
            {
                try { ShowNotice(notice); }
                catch (Exception ex) { Trace($"notice show: {ex}"); }
            });
        }
        catch (Exception ex) { Trace($"notice branch: {ex}"); }
    }

    private async Task ProbeWordCardAsync()
    {
        try
        {
            if (_translation is not { } translation) return;
            var origin = CapturedSelection.Empty(
                WindowsSelectionCapture.CurrentCursorPoint());
            ShowLoading("charge", origin);
            var result = await translation.TranslateAsync("charge", _settings);
            Trace($"wordcard: ok={result.Succeeded} model={result.Model} dictionary={result.Dictionary is not null}");
            ShowCard(result, origin);
        }
        catch (Exception ex) { Trace($"wordcard: {ex}"); }
    }

    // 用不同文本绕开缓存，单独测量冷启动和复用连接后的延迟。
    private async Task ProbeTranslationAsync()
    {
        string[] samples =
        [
            "The quick brown fox jumps over the lazy dog.",
            "Translation latency is what this probe measures.",
            "Warm connections are why the second call is quicker.",
        ];
        for (var i = 0; i < samples.Length; i++)
        {
            var origin = CapturedSelection.Empty(
                WindowsSelectionCapture.CurrentCursorPoint());
            var wall = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (_translation is not { } translation) return;
                var loadStart = wall.ElapsedMilliseconds;
                ShowLoading(samples[i], origin);
                var loadEnd = wall.ElapsedMilliseconds;
                var result = await translation.TranslateAsync(samples[i], _settings);
                var callEnd = wall.ElapsedMilliseconds;
                Trace($"translate hook [{i}]: loading={loadEnd - loadStart}ms call={callEnd - loadEnd}ms provider={result.ElapsedMs}ms ok={result.Succeeded} cache={result.FromCache} err={result.Error?.Code}/{result.Error?.Message}");
                ShowCard(result, origin);
                wall.Stop();
                Trace($"translate hook [{i}]: card={wall.ElapsedMilliseconds - callEnd}ms total={wall.ElapsedMilliseconds}ms");
            }
            catch (Exception ex)
            {
                wall.Stop();
                Trace($"translate hook [{i}] threw after {wall.ElapsedMilliseconds}ms: {ex}");
            }
        }
    }

    // 第一轮构造页面，第二轮走缓存；分别记录导航调用和首帧布局耗时。
    private async Task ProbeNavigationAsync()
    {
        // FT_UITEST_SIZE=1456x914 -> 先把窗口改成目标尺寸再量：默认 1040 窗口可用宽只够单列，
        // 全屏时是两列，布局成本不同，不先调过去量出来的数偏低。
        var sizeSetting = Environment.GetEnvironmentVariable("FT_UITEST_SIZE");
        if (!string.IsNullOrEmpty(sizeSetting))
        {
            var parts = sizeSetting.Split('x');
            if (parts.Length == 2
                && double.TryParse(parts[0], out var windowWidth)
                && double.TryParse(parts[1], out var windowHeight))
            {
                _mainWindow!.WindowState = System.Windows.WindowState.Normal;
                _mainWindow.Width = windowWidth;
                _mainWindow.Height = windowHeight;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            }
        }

        MainPageId[] order =
        [
            MainPageId.Home, MainPageId.Word, MainPageId.Phrase, MainPageId.Sentence, MainPageId.Review,
            MainPageId.Document, MainPageId.Speech, MainPageId.SpeechHistory, MainPageId.Plan, MainPageId.Account, MainPageId.Settings,
        ];
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var id in order)
            {
                var wall = System.Diagnostics.Stopwatch.StartNew();
                _mainWindow!.ShowPage(id);
                var call = wall.ElapsedMilliseconds;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                Trace($"nav pass={pass} page={id} call={call}ms frame={wall.ElapsedMilliseconds - call}ms");
                await Task.Delay(150);
            }
        }
    }

    private void ProbeImage(string uitest)
    {
        try
        {
            var window = EnsureImageWindow();
            if (uitest == "image-loading")
            {
                window.ShowLoading("截图翻译 · 正在翻译");
                return;
            }

            var note = new ImageNoteContext("The quick brown fox jumped over the lazy dog.", "Chinese", "English", "qwen-mt-flash");
            if (uitest == "image-partial")
            {
                // 预览图后到时，用户已经可以先修改 OCR 文本。
                window.ShowResult(null, "截图翻译 · 正在生成译图", SampleLines, false, note, picturePending: true);
                return;
            }

            window.ShowResult(BuildSampleCapture(), "截图翻译 · 3 行 · qwen-mt-image", SampleCaptureText, true, note);
            if (uitest != "image-saved") return;
            window.MarkSaved();
            ToastWindow.ShowNoteSaved(NoteKind.Word);
        }
        catch (Exception ex) { Trace($"{uitest}: {ex}"); }
    }

    private void ProbeNoticeThenResult()
    {
        try
        {
            var origin = CapturedSelection.Empty(WindowsSelectionCapture.CurrentCursorPoint());
            _card!.ShowNotice("已复制");
            // 提示的旧定时器不能把随后显示的正常结果关掉。
            ScheduleUiProbe((_, _) => ShowCard(new TranslationResult(
                "notice-probe", "result-card-still-visible", "en", "zh", "qwen-mt-flash", 0, true), origin), 300);
        }
        catch (Exception ex) { Trace($"notice-then-result: {ex}"); }
    }

    private void ProbeDocument(string uitest)
    {
        try
        {
            ShowDocument();
            if (uitest == "document") return;

            _mainWindow?.ReportDocumentProgress(0.35, 42, 120);
            if (uitest == "document-progress") return;

            List<DocumentSegment> failed = uitest == "document-failed"
                ?
                [
                    new DocumentSegment(17, "/word/document.xml#p18",
                        "这一段里有 ⟦1⟧ 之类的受保护片段，模型没能原样还回来。", null, SegmentStatus.Failed),
                    new DocumentSegment(64, "/word/document.xml#p65",
                        "To be translated — the gateway refused this segment three times.", null, SegmentStatus.Failed),
                ]
                : [];
            _mainWindow?.PresentDocument(new DocumentJobResult(
                @"C:\Users\Public\Documents\季度报告.en.docx", 120, failed.Count, 8_432)
            { Failed = failed });
        }
        catch (Exception ex) { Trace($"uitest document: {ex}"); }
    }

    private void ProbeSpeech(string uitest)
    {
        try
        {
            if (uitest == "speech")
            {
                ShowPage(MainPageId.Speech);
                return;
            }

            var speechWindow = GetOrCreateSpeechWindow();
            speechWindow.BeginSession();
            if (uitest == "speech-window-failed")
            {
                speechWindow.EndSession("无法连接语音服务，请稍后再试");
                return;
            }
            // v106: 终稿但没有译文要显式标「未翻译」；草稿行不标，否则每句出字前
            // 都会闪一下「未翻译」。这个入口只喂演示行，不联网。
            if (uitest == "speech-window-untranslated")
            {
                speechWindow.ShowLine(new SpeechTranscriptLine(1,
                    "Revenue is up twelve percent year over year.",
                    "营收同比增长了百分之十二。", true, DateTimeOffset.Now), _settings.SpeechMaxSentences);
                speechWindow.ShowLine(new SpeechTranscriptLine(2,
                    "We're seeing strong demand in the enterprise segment.",
                    "", true, DateTimeOffset.Now), _settings.SpeechMaxSentences);
                speechWindow.ShowLine(new SpeechTranscriptLine(3,
                    "Margins held steady through the quarter.",
                    "", false, DateTimeOffset.Now), _settings.SpeechMaxSentences);
                speechWindow.SetUsage(240);
                return;
            }
            var max = _settings.SpeechMaxSentences;
            speechWindow.ShowLine(new SpeechTranscriptLine(1, "And that brings us to the quarterly numbers.",
                "这就把我们带到了本季度的数字。", true, DateTimeOffset.Now), max);
            speechWindow.ShowLine(new SpeechTranscriptLine(2, "Revenue is up twelve percent year over year.",
                "营收同比增长了百分之十二。", true, DateTimeOffset.Now), max);
            speechWindow.ShowLine(new SpeechTranscriptLine(3, "We're seeing strong demand in the enterprise segment.",
                "企业级市场的需求非常强劲。", false, DateTimeOffset.Now), max);
            speechWindow.SetUsage(840);
            if (uitest == "speech-window-paused") speechWindow.PauseSession();
        }
        catch (Exception ex) { Trace($"uitest speech: {ex}"); }
    }

    private void ProbeNotes()
    {
        try
        {
            var note = new Note(
                Guid.NewGuid(), NoteKind.Word, "charge", "指控", "en", "zh", "ECDICT", "chrome", "",
                1761700000, 1761700000,
                Dictionary: new DictionaryEntry(
                    "charge", "/tʃɑːdʒ/",
                    [
                        new DictionarySense("n.", ["指控", "费用", "冲锋", "电荷"]),
                        new DictionarySense("v.", ["控诉", "收费", "使充电"]),
                    ],
                    ["charges", "charged", "charging"],
                    ["高考", "四级", "六级", "考研"]));
            ShowMainWindow();
            _mainWindow?.ShowNoteDemo(note);
        }
        catch (Exception ex) { Trace($"uitest notes-demo: {ex}"); }
    }

    private void ProbeToast(string uitest)
    {
        try
        {
            if (uitest == "toast")
            {
                ToastWindow.ShowSuccess("注册成功，已自动登录，免费额度立刻可用。");
            }
            else
            {
                ToastWindow.Show("未登录：翻译、单词本同步与语音翻译都用不了。", "去登录",
                    () => ShowPage(MainPageId.Account));
            }
        }
        catch (Exception ex) { Trace($"uitest toast: {ex}"); }
    }

    /// <summary>
    /// 画一张截屏区域的替身，好让 QA 钩子不必走框选浮层也能给截屏翻译卡拍照。
    /// </summary>
    private static byte[] BuildSampleCapture()
    {
        var visual = new System.Windows.Controls.Border
        {
            Width = 760,
            Height = 300,
            Background = System.Windows.Media.Brushes.White,
            Padding = new System.Windows.Thickness(26),
            Child = new System.Windows.Controls.TextBlock
            {
                Text = SampleCaptureText,
                FontSize = 20,
                LineHeight = 44,
                Foreground = System.Windows.Media.Brushes.Black,
                TextWrapping = System.Windows.TextWrapping.Wrap,
            },
        };
        var render = new System.Windows.Media.Imaging.RenderTargetBitmap(
            760, 300, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        // 从未测量或排布过的 visual 会渲染成空位图：必须先跑一遍布局，
        // RenderTargetBitmap 才能看到东西。
        visual.Measure(new System.Windows.Size(760, 300));
        visual.Arrange(new System.Windows.Rect(0, 0, 760, 300));
        render.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(render));
        using var stream = new System.IO.MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
