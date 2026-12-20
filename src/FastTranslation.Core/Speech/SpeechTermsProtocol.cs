using System.Globalization;

namespace FastTranslation.Core.Speech;

/// <summary>订阅和语音握手共用的报价展示能力；实际权益和费率只由服务端决定。</summary>
public static class SpeechTermsProtocol
{
    /// <summary>能在付款前展示标准和实时两种折算方式的协议版本。</summary>
    public const int Version = 2;

    /// <summary>跨设备恢复订单、语音预检和 WebSocket 握手使用同一声明。</summary>
    public const string Header = "X-FT-Speech-Terms";

    /// <summary>协议版本的 HTTP 表示。</summary>
    public static string HeaderValue { get; } = Version.ToString(CultureInfo.InvariantCulture);
}
