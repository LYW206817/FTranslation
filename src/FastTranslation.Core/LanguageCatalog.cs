namespace FastTranslation.Core;

public sealed record LanguageInfo(string Code, string ApiName, string DisplayName);

/// <summary>
/// 目标语言目录。ApiName 是 Qwen-MT 要求的英文语言名；
/// DisplayName 是 zh-CN 界面标签。清单来源见 Qwen-MT 文档——
/// beta 前必须把完整的 92 种语言与官方页面核对一遍。
/// </summary>
public static class LanguageCatalog
{
    public const string ChineseCode = "zh";
    public const string EnglishCode = "en";

    public static readonly IReadOnlyList<LanguageInfo> Languages = new LanguageInfo[]
    {
        new("zh", "Chinese", "中文(简体)"),
        new("en", "English", "英语"),
        new("ja", "Japanese", "日语"),
        new("ko", "Korean", "韩语"),
        new("de", "German", "德语"),
        new("fr", "French", "法语"),
        new("es", "Spanish", "西班牙语"),
        new("pt", "Portuguese", "葡萄牙语"),
        new("ru", "Russian", "俄语"),
        new("it", "Italian", "意大利语"),
        new("ar", "Arabic", "阿拉伯语"),
        new("hi", "Hindi", "印地语"),
        new("th", "Thai", "泰语"),
        new("vi", "Vietnamese", "越南语"),
        new("id", "Indonesian", "印尼语"),
        new("ms", "Malay", "马来语"),
        new("tr", "Turkish", "土耳其语"),
        new("nl", "Dutch", "荷兰语"),
        new("pl", "Polish", "波兰语"),
        new("sv", "Swedish", "瑞典语"),
        new("da", "Danish", "丹麦语"),
        new("fi", "Finnish", "芬兰语"),
        new("no", "Norwegian", "挪威语"),
        new("cs", "Czech", "捷克语"),
        new("sk", "Slovak", "斯洛伐克语"),
        new("hu", "Hungarian", "匈牙利语"),
        new("ro", "Romanian", "罗马尼亚语"),
        new("bg", "Bulgarian", "保加利亚语"),
        new("el", "Greek", "希腊语"),
        new("he", "Hebrew", "希伯来语"),
        new("uk", "Ukrainian", "乌克兰语"),
        new("fa", "Persian", "波斯语"),
        new("ur", "Urdu", "乌尔都语"),
        new("bn", "Bengali", "孟加拉语"),
        new("ta", "Tamil", "泰米尔语"),
        new("te", "Telugu", "泰卢固语"),
        new("ml", "Malayalam", "马拉雅拉姆语"),
        new("kn", "Kannada", "卡纳达语"),
        new("mr", "Marathi", "马拉地语"),
        new("gu", "Gujarati", "古吉拉特语"),
        new("pa", "Punjabi", "旁遮普语"),
        new("my", "Burmese", "缅甸语"),
        new("km", "Khmer", "高棉语"),
        new("lo", "Lao", "老挝语"),
        new("si", "Sinhala", "僧伽罗语"),
        new("ne", "Nepali", "尼泊尔语"),
        new("mn", "Mongolian", "蒙古语"),
        new("kk", "Kazakh", "哈萨克语"),
        new("uz", "Uzbek", "乌兹别克语"),
        new("az", "Azerbaijani", "阿塞拜疆语"),
        new("ka", "Georgian", "格鲁吉亚语"),
        new("hy", "Armenian", "亚美尼亚语"),
        new("sr", "Serbian", "塞尔维亚语"),
        new("hr", "Croatian", "克罗地亚语"),
        new("bs", "Bosnian", "波斯尼亚语"),
        new("sl", "Slovenian", "斯洛文尼亚语"),
        new("lt", "Lithuanian", "立陶宛语"),
        new("lv", "Latvian", "拉脱维亚语"),
        new("et", "Estonian", "爱沙尼亚语"),
        new("sq", "Albanian", "阿尔巴尼亚语"),
        new("mk", "Macedonian", "马其顿语"),
        new("sw", "Swahili", "斯瓦希里语"),
        new("am", "Amharic", "阿姆哈拉语"),
        new("ha", "Hausa", "豪萨语"),
        new("yo", "Yoruba", "约鲁巴语"),
        new("zu", "Zulu", "祖鲁语"),
        new("af", "Afrikaans", "南非荷兰语"),
        new("ca", "Catalan", "加泰罗尼亚语"),
        new("gl", "Galician", "加利西亚语"),
        new("eu", "Basque", "巴斯克语"),
        new("is", "Icelandic", "冰岛语"),
        new("ga", "Irish", "爱尔兰语"),
        new("cy", "Welsh", "威尔士语"),
        new("be", "Belarusian", "白俄罗斯语"),
    };

    private static readonly IReadOnlyDictionary<string, LanguageInfo> ByCode =
        Languages.ToDictionary(l => l.Code, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, LanguageInfo> ByApiName =
        Languages.ToDictionary(l => l.ApiName, StringComparer.OrdinalIgnoreCase);

    /// <summary>实时同传可选的目标代码与显示名。只补同传特有的名称，不扩充标准翻译的语种表。</summary>
    public static IReadOnlyDictionary<string, string> LiveTranslationTargets { get; } =
        Speech.LiveTargetCodes.All.ToDictionary(code => code, code => code switch
        {
            "zh" => "中文",
            "yue" => "粤语",
            "nb" => "挪威语（书面）",
            "fil" => "菲律宾语",
            "ast" => "阿斯图里亚斯语",
            "ceb" => "宿务语",
            "jv" => "爪哇语",
            "ky" => "吉尔吉斯语",
            "tg" => "塔吉克语",
            _ => ByCode[code].DisplayName
        }, StringComparer.Ordinal).AsReadOnly();

    /// <summary>标准语音的目标语种取语音和文本翻译共同支持的范围。</summary>
    public static IReadOnlyDictionary<string, string> StandardSpeechTargets { get; } =
        LiveTranslationTargets.Where(entry => ByCode.ContainsKey(entry.Key))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal).AsReadOnly();

    public static bool TryGet(string code, out LanguageInfo info)
    {
        info = code is null ? null! : ByCode.GetValueOrDefault(code)!;
        return info is not null;
    }

    /// <summary>Qwen-MT 要求英文语言名；查不到时回落到语言码本身。</summary>
    public static string ToApiName(string code) => TryGet(code, out var info) ? info.ApiName : code;

    /// <summary>词典返回语言码，在线翻译返回英文语言名。结果卡统一显示本地名称，未知值原样保留。</summary>
    public static string DisplayNameForApiName(string apiName) =>
        TryGet(apiName, out var info) || ByApiName.TryGetValue(apiName, out info) ? info.DisplayName : apiName;
}
