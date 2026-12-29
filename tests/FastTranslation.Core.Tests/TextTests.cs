using FastTranslation.Core;
using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Core.Tests;

public class TextNormalizationTests
{
    [Theory]
    [InlineData("  hello   world  ", "hello world")]
    [InlineData("a\r\nb\nc", "a b c")]
    [InlineData("你好\u200B世界", "你好世界")] // 零宽空格(ZWSP)被丢弃(Cf 类)
    [InlineData("　　全角空格", "全角空格")]  // 表意空格被折叠
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void Normalize_Cases(string input, string expected)
    {
        Assert.Equal(expected, TextNormalization.Normalize(input));
    }

    [Fact]
    public void IsMeaningful_False_WhenOnlyPunctuation()
    {
        Assert.False(TextNormalization.IsMeaningful("...!?"));
        Assert.True(TextNormalization.IsMeaningful("hi"));
    }
}

public class LanguagePolicyTests
{
    [Theory]
    [InlineData("42. 比较Nimbus VM2、CLS和Orchestra两类服务的区别。")]
    [InlineData("SkyBridge 与 Portal")]
    [InlineData("SDK 和 API")]
    [InlineData("Nimbus 服务")]
    [InlineData("简述PostgreSQL的用途")]
    public async Task ChineseWithProductNamesUsesTheSameDirectionForRequestAndCard(string text)
    {
        using var provider = new FakeProvider();
        var service = new TranslationService(provider);
        var result = await service.TranslateAsync(text, new AppSettings { SourceLanguage = "auto", TargetLanguage = "auto" });

        Assert.Equal(("Chinese", "English"), (result.SourceLanguage, result.TargetLanguage));
        Assert.Equal("中文(简体)", SourceLanguageDetector.DisplaySource("auto", result.RequestText));
        Assert.Equal(text, result.RequestText);
    }

    [Theory]
    [InlineData("What is the meaning of 计算 in English?", "英语")]
    [InlineData("What is 虚拟化?", "英语")]
    [InlineData("mixed 中英 text", "自动检测")]
    [InlineData("How do you translate 云计算与服务 into English?", "英语")]
    public void ChineseFragmentDoesNotMakeAnEnglishSentenceChinese(string text, string label)
    {
        Assert.Equal(("en", "zh"), LanguagePolicy.Resolve("auto", "auto", text));
        Assert.Equal(label, SourceLanguageDetector.DisplaySource("auto", text));
    }

    [Fact]
    public void MixedLanguageDoesNotOverrideManualPreferencesOrSpeechDetection()
    {
        Assert.Equal(("auto", "ja"), LanguagePolicy.Resolve("auto", "ja", "SDK 和 API"));
        Assert.Equal(("en", "zh"), LanguagePolicy.Resolve("en", "zh", "SDK 和 API"));
        Assert.Equal("英语", SourceLanguageDetector.DisplaySource("en", "SDK 和 API"));
        Assert.Equal("zh", SourceLanguageDetector.Detect("What is the meaning of 计算 in English?").Code);
    }

    [Theory]
    [InlineData("你好世界", "en")]
    [InlineData("hello world", "zh")]
    [InlineData("mixed 中英 text", "zh")]
    public void AutoTarget_Detects(string text, string expectedTarget)
    {
        Assert.Equal(expectedTarget, LanguagePolicy.DetectTarget(text, "auto"));
    }

    [Fact]
    public void FixedTarget_RespectsUser()
    {
        Assert.Equal("ja", LanguagePolicy.DetectTarget("hello", "ja"));
    }

    [Fact]
    public void Resolve_SendsEnglishNames()
    {
        var (source, target) = LanguagePolicy.Resolve("auto", "auto", "你好");
        Assert.Equal(("zh", "en"), (source, target));
    }

    /// <summary>v127: 用户指定目标语言时源语言无从推断，必须留给模型检测。</summary>
    [Fact]
    public void Resolve_WithAnExplicitTarget_LetsTheModelDetectTheSource()
    {
        var (source, target) = LanguagePolicy.Resolve("auto", "ja", "hello world");
        Assert.Equal(("auto", "ja"), (source, target));
    }

    [Fact]
    public void Resolve_KeepsAnExplicitSource()
    {
        var (source, target) = LanguagePolicy.Resolve("en", "zh", "hello");
        Assert.Equal(("en", "zh"), (source, target));
    }
}

public class LanguageCatalogTests
{
    [Fact]
    public void ApiNames_AreEnglish()
    {
        Assert.Equal("Chinese", LanguageCatalog.ToApiName("zh"));
        Assert.Equal("English", LanguageCatalog.ToApiName("en"));
        Assert.Equal("Japanese", LanguageCatalog.ToApiName("ja"));
    }

    [Fact]
    public void Catalog_HasUniqueCodes()
    {
        var codes = LanguageCatalog.Languages.Select(l => l.Code).ToArray();
        Assert.Equal(codes.Length, codes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void DisplayNameForApiName_MapsBackToLabel()
    {
        Assert.Equal("中文(简体)", LanguageCatalog.DisplayNameForApiName("Chinese"));
        Assert.Equal("葡萄牙语", LanguageCatalog.DisplayNameForApiName("Portuguese"));
    }

    [Fact]
    public void DisplayNameForApiName_UnknownFallsBack()
    {
        Assert.Equal("Klingon", LanguageCatalog.DisplayNameForApiName("Klingon"));
    }
}

public class SettingsServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ft-tests-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public void Invalid_speech_shortcut_preserves_existing_sidebar_and_opt_out(string value)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, $$"""{"SpeechHotkey":{{value}},"SidebarCollapsed":true,"SaveSpeechHistory":false}""");
        var service = new SettingsService(_dir);
        var loaded = service.Load();
        Assert.Equal(AppSettings.Default().SpeechHotkey, loaded.SpeechHotkey);
        Assert.True(loaded.IsSidebarCollapsed);
        Assert.False(loaded.IsSpeechHistoryEnabled);
        service.Save(loaded);
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        Assert.False(json.RootElement.GetProperty("SaveSpeechHistory").GetBoolean());
        Assert.True(json.RootElement.GetProperty("SidebarCollapsed").GetBoolean());
    }

    [Fact]
    public void Speech_mode_and_targets_round_trip_separately_with_live_as_the_upgrade_default()
    {
        var service = new SettingsService(_dir);
        var settings = service.Load();
        Assert.Equal(SpeechMode.Live, settings.SpeechMode);
        settings.SpeechLiveTargetLanguage = "ja";
        settings.SpeechMode = SpeechMode.Standard;
        settings.SpeechStandardTargetLanguage = "en";
        service.Save(settings);
        var saved = service.Load();
        Assert.Equal(SpeechMode.Standard, saved.SpeechMode);
        Assert.Equal("en", saved.SpeechStandardTargetLanguage);
        Assert.Equal("ja", saved.SpeechLiveTargetLanguage);
        saved.SpeechStandardTargetLanguage = "auto";
        Assert.Equal("zh", saved.SpeechStandardTargetLanguage);
    }

    [Fact]
    public void Missing_appearance_settings_use_translucent_black_with_white_text()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"SpeechLiveTargetLanguage":"ja"}""");
        var settings = new SettingsService(_dir).Load();
        Assert.Equal("ja", settings.SpeechLiveTargetLanguage);
        Assert.Equal(36, settings.SpeechBackgroundTransparency);
        Assert.Equal("#000000", settings.SpeechColors.Background);
        Assert.Equal("#FFFFFF", settings.SpeechColors.Text);
        Assert.Equal(100, settings.SpeechFontScale);
        Assert.True(settings.IsSpeechAutoWidth);
        Assert.Null(settings.SpeechCaptionSize);
        Assert.Null(settings.SpeechTranscriptSize);
    }

    [Fact]
    public void Speech_width_mode_preserves_independent_caption_and_transcript_sizes()
    {
        var service = new SettingsService(_dir);
        var settings = service.Load();
        settings.IsSpeechAutoWidth = false;
        settings.SpeechCaptionSize = new(456, 162, 160);
        settings.SpeechTranscriptSize = new(712, 315);
        service.Save(settings);
        var manual = service.Load();
        Assert.False(manual.IsSpeechAutoWidth);
        manual.IsSpeechAutoWidth = true;
        service.Save(manual);
        var automatic = service.Load();
        Assert.True(automatic.IsSpeechAutoWidth);
        Assert.Equal(new SpeechWindowSize(456, 162, 160), automatic.SpeechCaptionSize);
        Assert.Equal(new SpeechWindowSize(712, 315), automatic.SpeechTranscriptSize);
    }

    [Fact]
    public void Legacy_speech_size_keeps_manual_dimensions_without_a_font_scale()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            """{"SpeechAutoWidth":false,"SpeechCaptionSize":{"Width":387,"Height":154},"SpeechFontScale":180}""");
        var settings = new SettingsService(_dir).Load();
        Assert.Equal(new SpeechWindowSize(387, 154, 100), settings.SpeechCaptionSize);
        Assert.Equal(180, settings.SpeechFontScale);
        Assert.False(settings.IsSpeechAutoWidth);
    }

    [Fact]
    public void Invalid_window_dimensions_keep_other_speech_preferences()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            """{"SpeechAutoWidth":false,"SpeechCaptionSize":{"Width":-1,"Height":150},"SpeechTranscriptSize":{},"SpeechFontScale":120}""");
        var settings = new SettingsService(_dir).Load();
        Assert.False(settings.IsSpeechAutoWidth);
        Assert.Null(settings.SpeechCaptionSize);
        Assert.Null(settings.SpeechTranscriptSize);
        Assert.Equal(120, settings.SpeechFontScale);
    }

    [Fact]
    public void Changing_one_caption_color_keeps_contrast_and_saves_both_choices()
    {
        var service = new SettingsService(_dir);
        var settings = service.Load();
        var colors = settings.SpeechColors.WithBackground("#ECEEF1");
        Assert.Equal("#172033", colors.Text);
        Assert.Equal("#000000", colors.WithText("#FFE08A").Background);
        settings.SpeechColors = colors.WithBackground("#142440").WithText("#FFE08A");
        service.Save(settings);
        var saved = service.Load();
        Assert.Equal("#142440", saved.SpeechColors.Background);
        Assert.Equal("#FFE08A", saved.SpeechColors.Text);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"Background":"red","Text":null}""")]
    [InlineData("""{"Background":"#000000","Text":"#172033"}""")]
    public void Invalid_colors_do_not_reset_other_speech_preferences(string colors)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            $$"""{"SpeechColors":{{colors}},"SpeechFontScale":125,"SpeechBackgroundTransparency":59}""");
        var settings = new SettingsService(_dir).Load();
        Assert.Equal(AppSettings.Default().SpeechColors, settings.SpeechColors);
        Assert.Equal(125, settings.SpeechFontScale);
        Assert.Equal(59, settings.SpeechBackgroundTransparency);
    }

    [Theory]
    [InlineData(45, 130, 45, 130)]
    [InlineData(0, 80, 0, 80)]
    [InlineData(100, 180, 100, 180)]
    [InlineData(-5, 400, 0, 180)]
    [InlineData(120, 0, 100, 80)]
    public void Speech_appearance_round_trips_and_clamps_out_of_range_settings(
        int transparency, int scale, int expectedTransparency, int expectedScale)
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "settings.json");
        File.WriteAllText(file, $$"""{"SpeechBackgroundTransparency":{{transparency}},"SpeechFontScale":{{scale}},"SpeechLiveTargetLanguage":"de"}""");
        var service = new SettingsService(_dir);
        service.Save(service.Load());
        var saved = service.Load();
        Assert.Equal(expectedTransparency, saved.SpeechBackgroundTransparency);
        Assert.Equal(expectedScale, saved.SpeechFontScale);
        Assert.Equal("de", saved.SpeechLiveTargetLanguage);
    }

    [Theory]
    [InlineData("""{"SpeechLiveTranslation":false,"SpeechTargetLanguage":"fr","SpeechShowSource":false}""", "zh")]
    [InlineData("""{"SpeechLiveTranslation":false,"SpeechLiveTargetLanguage":"ja","SpeechTargetLanguage":"fr"}""", "ja")]
    [InlineData("""{"SpeechLiveTargetLanguage":"auto"}""", "zh")]
    public void Live_target_survives_upgrade_or_defaults_to_Chinese(string json, string target)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), json);
        var service = new SettingsService(_dir);
        var settings = service.Load();
        Assert.Equal(target, settings.SpeechLiveTargetLanguage);
        service.Save(settings);
        Assert.Equal(target, service.Load().SpeechLiveTargetLanguage);
    }

    [Fact]
    public void Live_targets_use_their_own_provider_codes_and_all_have_labels()
    {
        var targets = LanguageCatalog.LiveTranslationTargets;
        Assert.Equal(60, targets.Count);
        Assert.Equal("粤语", targets["yue"]);
        Assert.Contains("挪威语", targets["nb"]);
        Assert.DoesNotContain("no", targets.Keys);
        Assert.DoesNotContain("auto", targets.Keys);
        Assert.All(targets, pair =>
        {
            Assert.False(string.IsNullOrWhiteSpace(pair.Value));
            Assert.Equal(pair.Key, new AppSettings { SpeechLiveTargetLanguage = pair.Key }.SpeechLiveTargetLanguage);
        });
    }

    [Fact]
    public void SaveLoad_RoundTrips()
    {
        var service = new SettingsService(_dir);
        var settings = new AppSettings { Model = "qwen-mt-plus", Hotkey = "Ctrl+Shift+D", ClipboardFallbackEnabled = false, SoftwareRendering = true };
        service.Save(settings);

        var loaded = new SettingsService(_dir).Load();
        Assert.Equal("qwen-mt-plus", loaded.Model);
        Assert.Equal("Ctrl+Shift+D", loaded.Hotkey);
        Assert.False(loaded.ClipboardFallbackEnabled);
        Assert.True(loaded.SoftwareRendering);
    }

    [Fact]
    public void Software_rendering_defaults_to_off()
    {
        Assert.False(AppSettings.Default().SoftwareRendering);
    }

    [Fact]
    public void Missing_software_rendering_field_falls_back_to_off()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"Model":"qwen-mt-plus"}""");
        var loaded = new SettingsService(_dir).Load();
        Assert.False(loaded.SoftwareRendering);
    }

    [Fact]
    public void CorruptFile_FallsBackToDefaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{ not valid json !!");
        var service = new SettingsService(_dir);
        var loaded = service.Load();
        Assert.Equal("qwen-mt-flash", loaded.Model);
        Assert.False(loaded.IsSpeechHistoryEnabled);
        Assert.True(service.HasLoadError);
        Assert.False(service.TrySave(loaded));
        Assert.Equal("{ not valid json !!", File.ReadAllText(Path.Combine(_dir, "settings.json")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}
