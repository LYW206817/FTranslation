using System.Net.WebSockets;
using FastTranslation.Server.Gateway;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    private sealed class LiveFactory(string workspace = "workspace", string rate = "2", int maxSeconds = 30, int dailyBudgetMicros = 2_000_000, bool withCheckout = false)
        : SpeechGatewayFactory, ILiveTranslationConnector, IStandardSpeechConnector
    {
        private readonly (FakeWebSocket Model, FakeWebSocket Gateway) _pair = FakeWebSocket.CreatePair();

        private (FakeWebSocket Model, FakeWebSocket Gateway) _standard = FakeWebSocket.CreatePair();
        protected override int QuotaCharsPerSecond => withCheckout ? 50 : 20;
        private readonly string _qr = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ft-voice-" + Guid.NewGuid().ToString("N") + ".png");
        public FakeWebSocket StandardSocket => _standard.Model;

        internal void PrepareNextStandardSession() => _standard = FakeWebSocket.CreatePair();
        public FakeWebSocket UpstreamSocket => _pair.Model;
        public Uri? Endpoint { get; private set; }
        internal Func<CancellationToken, Task<WebSocket>>? OnSwitch { get; set; }
        internal TimeSpan InitialConnectDelay { get; set; }
        internal Action<CancellationToken>? OnPrepare { get; set; }
        internal Func<Task>? AfterPreparationCanceledAsync { get; set; }
        internal int Connections { get; private set; }
        internal Action<IWebHostBuilder>? ConfigureTrial { get; init; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            ConfigureTrial?.Invoke(builder);
            if (withCheckout)
                File.WriteAllBytes(_qr, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII="));
            const string prefix = "Server:Gateway:Speech:";
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [prefix + "WorkspaceId"] = workspace,
                [prefix + "DailyBudgetMicros"] = dailyBudgetMicros.ToString(System.Globalization.CultureInfo.InvariantCulture),
                // 留够第二次预检的额度，以便单独验证两种模式共享并发名额。
                [prefix + "MaxSecondsPerSession"] = maxSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [prefix + "LiveTranslation:Enabled"] = "true",
                ["Server:Payment:WeChatQrPath"] = withCheckout ? _qr : "",
                // 合成费率仅用于审计增量换算，与实际运营配置无关。
                [prefix + "LiveTranslation:AudioInputPerMillionTokens"] = rate,
                [prefix + "LiveTranslation:TextOutputPerMillionTokens"] = "3"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILiveTranslationConnector>(this);
                services.AddSingleton<IStandardSpeechConnector>(this);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && withCheckout) File.Delete(_qr);
        }

        public Task<WebSocket> ConnectAsync(SpeechOptions options, string apiKey, CancellationToken ct)
        {
            Assert.Equal(UpstreamKey, apiKey);
            return Task.FromResult<WebSocket>(_standard.Gateway);
        }

        public async Task<WebSocket> ConnectAsync(Uri endpoint, string apiKey, Task? allowUpgrade, CancellationToken ct)
        {
            if (allowUpgrade is not null)
            {
                OnPrepare?.Invoke(ct);
                try { await allowUpgrade.WaitAsync(ct); }
                catch (OperationCanceledException) when (AfterPreparationCanceledAsync is not null)
                {
                    await AfterPreparationCanceledAsync();
                    throw;
                }
            }
            Endpoint = endpoint;
            Assert.Equal(UpstreamKey, apiKey);
            if (Connections == 0 && InitialConnectDelay > TimeSpan.Zero) await Task.Delay(InitialConnectDelay, ct);
            if (++Connections > 1 && OnSwitch is not null) return await OnSwitch(ct);
            return _pair.Gateway;
        }
    }
}
