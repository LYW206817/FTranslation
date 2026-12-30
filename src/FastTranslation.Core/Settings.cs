using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastTranslation.Core;

/// <summary>拖边后的宽高（DIP）和当时的字号百分比。旧配置缺少字号时按 100% 处理，全文忽略字号。</summary>
public sealed record SpeechWindowSize(int Width, int Height, int FontScale = 100);

public sealed class AppSettings
{
    /// <summary>字幕和全文可选的最小字号百分比。</summary>
    public const int MinSpeechFontScale = 80;
    /// <summary>字幕和全文可选的最大字号百分比。</summary>
    public const int MaxSpeechFontScale = 180;

    public string TargetLanguage { get; set; } = "auto";
    public string SourceLanguage { get; set; } = "auto";
    public string Model { get; set; } = "qwen-mt-flash";
    public string Hotkey { get; set; } = "Ctrl+Alt+T";

    // 截图翻译单独一个热键：取词热键保持不变，两个入口互不影响
    private const string DefaultImageHotkey = "Ctrl+Alt+S";
    public string ImageHotkey
    {
        get;
        set => field = string.IsNullOrWhiteSpace(value) ? DefaultImageHotkey : value;
    } = DefaultImageHotkey;
    public bool ClipboardFallbackEnabled { get; set; } = true;
    public bool WriteBackEnabled { get; set; } = true;
    public List<string> ExcludedProcesses { get; set; } = new();

    public string OverrideBaseUrl { get; set; } = "";

    // 账号服务（FastTranslation.Server）。留空 = 内置默认主机；做成设置项而不是常量，
    // 这样测试服务器或自建部署都不必重新编译。
    public string AccountBaseUrl { get; set; } = "";
    public string Theme { get; set; } = "system";

    /// <summary>本机主窗口只显示导航图标。默认展开，用户主动切换后记住选择。</summary>
    [JsonPropertyName("SidebarCollapsed")]
    public bool IsSidebarCollapsed { get; set; }

    // v115：低内存模式（软件渲染）默认关闭。v113 曾为了压内存默认开启，但软件渲染下
    // 整窗重绘明显卡顿（用户反馈）。现在的折中：默认交给 WPF 走 GPU，保留这个开关给
    // 愿意用流畅度换内存的人。本机实测硬件渲染空闲约 150MB、走完 10 页约 270MB；
    // 软件渲染约 61MB / 65MB。缺字段的旧配置走默认值 false，无需迁移。
    public bool SoftwareRendering { get; set; }

    // 强调色(electro|lake|violet)。与主题正交，由顶栏或设置页即时刷新；
    // 缺字段的旧配置走默认值电光蓝，无需迁移。
    public string Accent { get; set; } = "electro";

    // 文档翻译记住上次的目标语言与目录：一份文档翻完常要接着翻下几份，
    // 每次重选语言和目录是纯粹的重复劳动。缺字段时 JSON 反序列化直接用默认值，无需迁移。
    public string DocumentTargetLanguage { get; set; } = "en";
    public string DocumentLastFolder { get; set; } = "";
    // 同传目标与取词翻译独立；旧配置缺少同传目标或值不可用时保持默认译为中文。
    private const string DefaultSpeechHotkey = "Ctrl+Alt+V";
    public string SpeechHotkey
    {
        get;
        set => field = string.IsNullOrWhiteSpace(value) ? DefaultSpeechHotkey : value;
    } = DefaultSpeechHotkey;
    public Speech.SpeechMode SpeechMode { get; set; }
    public string SpeechStandardTargetLanguage
    {
        get;
        set => field = value is not null && LanguageCatalog.StandardSpeechTargets.ContainsKey(value) ? value : LanguageCatalog.ChineseCode;
    } = LanguageCatalog.ChineseCode;

    public string SpeechLiveTargetLanguage
    {
        get;
        set => field = Speech.LiveTargetCodes.IsSupported(value) ? value : Speech.LiveTargetCodes.Default;
    } = Speech.LiveTargetCodes.Default;
    public int SpeechMaxSentences { get; set; } = 200;

    /// <summary>本机语音记录开关。只保存已结束会话的双语文本，不保存声音。</summary>
    [JsonPropertyName("SaveSpeechHistory")]
    public bool IsSpeechHistoryEnabled { get; set; } = true;

    /// <summary>语音浮窗的背景透明度百分比，0 表示不透明，100 表示透明。</summary>
    public int SpeechBackgroundTransparency
    {
        get;
        set => field = Math.Clamp(value, 0, 100);
    } = 36;

    public Speech.CaptionColors SpeechColors
    {
        get;
        set => field = value?.IsValid() == true ? value : Speech.CaptionColors.Default;
    } = Speech.CaptionColors.Default;

    /// <summary>字幕和全文共用的字号缩放百分比，100 表示各自的默认字号。</summary>
    public int SpeechFontScale
    {
        get;
        set => field = Math.Clamp(value, MinSpeechFontScale, MaxSpeechFontScale);
    } = 100;

    /// <summary>收起操作栏后按字幕内容缩窄底板，拖动的宽度为上限。全文始终使用自己的宽度。</summary>
    [JsonPropertyName("SpeechAutoWidth")]
    public bool IsSpeechAutoWidth { get; set; } = true;

    public SpeechWindowSize? SpeechCaptionSize
    {
        get;
        set => field = value is { Width: > 0, Height: > 0 } ? value : null;
    }

    public SpeechWindowSize? SpeechTranscriptSize
    {
        get;
        set => field = value is { Width: > 0, Height: > 0 } ? value : null;
    }

    public static AppSettings Default() => new();
}

/// <summary>
/// %LOCALAPPDATA%\FastTranslation\settings.json 里的 JSON 设置。
/// 任何读取/反序列化失败都回落到默认值（容忍损坏）。
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _directory;
    private readonly string _filePath;

    /// <summary>当前本机配置目录。与配置绑定的数据应使用同一目录，避免隔离运行时写入默认用户目录。</summary>
    public string DirectoryPath => _directory;

    /// <summary>已有配置读失败时，不能在退出或修改其他选项时把整份默认值写回去。</summary>
    public bool HasLoadError { get; private set; }

    public SettingsService(string? directory = null)
    {
        _directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTranslation");
        _filePath = Path.Combine(_directory, "settings.json");
    }

    public AppSettings Load()
    {
        HasLoadError = false;
        try
        {
            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return AppSettings.Default();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 暂时被占用和损坏的配置都可能保存着用户的禁存选择，不能当作首次运行。
            HasLoadError = true;
            return new AppSettings { IsSpeechHistoryEnabled = false };
        }
    }

    public bool TrySave(AppSettings settings)
    {
        try { Save(settings); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Save(AppSettings settings)
    {
        if (HasLoadError) throw new IOException("Cannot replace unreadable settings with fallback values.");
        Directory.CreateDirectory(_directory);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        // v127: 先写临时文件再原子替换。直接覆写时进程被杀或断电会留下半截 JSON，
        // Load 把解析失败静默当默认值，下一次保存就把热键、排除应用等全部配置永久覆盖。
        var temp = _filePath + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, _filePath, overwrite: true);
    }
}

/// <summary>
/// 用 DPAPI（CurrentUser）保存的 API Key。provider 拿到的是明文 Key；
/// 落盘时永远不会以未加密形式离开本机。
/// 平台说明：DPAPI 调用在 Platform.Windows（只有那里允许引 NuGet）；
/// Core 只定义抽象与测试用的内存实现。
/// </summary>
public interface ISecretStore
{
    void SaveSecret(string name, string value);
    string? LoadSecret(string name);
    void DeleteSecret(string name);
}

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _secrets = new();
    public void SaveSecret(string name, string value) => _secrets[name] = value;
    public string? LoadSecret(string name) => _secrets.GetValueOrDefault(name);
    public void DeleteSecret(string name) => _secrets.Remove(name);
}
