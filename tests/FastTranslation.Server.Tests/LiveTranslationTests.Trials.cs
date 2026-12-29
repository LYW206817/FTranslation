using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using Xunit;
using FilePath = System.IO.Path;

namespace FastTranslation.Server.Tests;

public sealed partial class LiveTranslationTests
{
    private sealed class TrialHost(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, proceed) =>
            {
                context.Connection.RemoteIpAddress = address;
                await proceed();
            });
            next(app);
        };
    }

    private sealed class TrialFiles : IDisposable
    {
        internal string Key { get; } = Guid.NewGuid().ToString("N");
        private string Run { get; } = Guid.NewGuid().ToString("N");
        internal string Control => FilePath.Combine(FilePath.GetTempPath(), $"ft-speech-{Key}.arm");
        private string Log(SpeechSide side) => FilePath.Combine(FilePath.GetTempPath(), $"ft-speech-{Run}-{side}.jsonl");
        internal bool HasGatewayLog => File.Exists(Log(SpeechSide.Gateway));

        internal TrialFiles(string name) => File.WriteAllText(Control, $"{Run} {name}");

        internal LiveFactory Create(string environment = "LocalQA", bool loopback = true) => new()
        {
            ConfigureTrial = builder =>
            {
                builder.UseEnvironment(environment);
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?> { [LocalSpeechTrace.EnvironmentKey] = Key }));
                builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter>(
                    new TrialHost(loopback ? IPAddress.Loopback : IPAddress.Parse("192.0.2.10"))));
            }
        };

        internal async Task<string> ReadAsync(SpeechSide side = SpeechSide.Gateway)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (File.Exists(Log(side)))
            {
                using var stream = new FileStream(Log(side), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var content = await reader.ReadToEndAsync(timeout.Token);
                if (content.Contains("\"dropped\":", StringComparison.Ordinal)) return content;
                await Task.Delay(20, timeout.Token);
            }
            throw new FileNotFoundException("Expected trial output.");
        }

        public void Dispose()
        {
            File.Delete(Control);
            File.Delete(Log(SpeechSide.Desktop));
            File.Delete(Log(SpeechSide.Gateway));
        }
    }

    [Theory]
    [InlineData("Baseline", 0.6)]
    [InlineData("LowerVad", 0.4)]
    [InlineData("NoFilter", 0.6)]
    [InlineData("MusicRecovery", 0.6)]
    public async Task Trial_settings_change_only_the_selected_variable_and_never_write_contentAsync(string name, double vad)
    {
        using var trial = new TrialFiles(name);
        using var factory = trial.Create();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var upstream = factory.UpstreamSocket;
        using var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync(Start);
        var session = (await ReceiveAsync(upstream, "session.update")).GetProperty("session");
        var detection = session.GetProperty("audio").GetProperty("input").GetProperty("turn_detection");
        Assert.Equal(vad, detection.GetProperty("threshold").GetDouble());
        Assert.Equal(200, detection.GetProperty("silence_duration_ms").GetInt32());
        var update = Updated.Replace("\"translation\"", "\"audio\":{\"input\":{\"turn_detection\":" +
            detection.GetRawText() + "}},\"translation\"", StringComparison.Ordinal);
        await upstream.SendTextAsync(update);
        await ReceiveAsync(socket, "ready");
        var mix = Tone(12000, 4000);
        var sent = await ForwardAsync(socket, upstream, mix);
        Assert.Equal(name == "NoFilter", mix.SequenceEqual(sent));
        await ForwardAsync(socket, upstream, mix);
        await upstream.SendTextAsync("""{"type":"input_audio_buffer.speech_started","audio_start_ms":320,"item_id":"private-item"}""");
        await upstream.SendTextAsync("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"private-item","delta":"private-word"}""");
        await CaptionAsync(socket, 1, "private-word", "", false);
        await upstream.SendTextAsync("""{"type":"conversation.item.created","previous_item_id":"private-item","item":{"role":"assistant","id":"private-output"}}""");
        await upstream.SendTextAsync("""{"type":"response.text.delta","item_id":"private-output","delta":"private-target"}""");
        await CaptionAsync(socket, 1, "private-word", "private-target", false);
        // 两秒样本产生字幕但无上游用量回执，沿用网关既有的五秒保底。
        await FinishLiveAsync(socket, upstream, 5);
        var log = await trial.ReadAsync();
        Assert.Contains("\"trial\":\"" + name + "\"", log);
        Assert.Contains("\"music\":true", log);
        Assert.Contains("\"point\":\"VadStart\"", log);
        Assert.Contains("\"point\":\"SourceDelta\"", log);
        Assert.Contains("\"point\":\"TargetDelta\"", log);
        Assert.Contains("\"point\":\"Configured\",\"vad\":" + (int)(vad * 1000), log);
        Assert.Contains("\"point\":\"CaptionOut\"", log);
        Assert.Contains("\"dropped\":0", log);
        Assert.DoesNotContain("private-", log);
        Assert.DoesNotContain(Convert.ToBase64String(sent.AsSpan(0, 60)), log);
        Assert.Equal(1, factory.Connections);
    }

    [Fact]
    public async Task Trial_standard_asr_and_mt_are_separate_and_content_freeAsync()
    {
        using var trial = new TrialFiles("Standard");
        using var factory = trial.Create();
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Standard);
        using var model = factory.StandardSocket;
        using var socket = await OpenStandardAsync(factory, http, model);
        await SendSpeechSampleAsync(socket, model);
        const string source = "Synthetic test phrase.";
        await model.SendTextAsync(RecoveryFrame(1, source));
        await CaptionAsync(socket, 1, source, "", false);
        await CaptionAsync(socket, 1, source, "translated", true);
        await FinishPreviewSessionAsync(socket, model);
        var log = await trial.ReadAsync();
        Assert.Contains("SourceDone", log);
        Assert.Contains("MtStart", log);
        Assert.Contains("MtDone", log);
        Assert.Contains("CaptionOut", log);
        Assert.DoesNotContain(source, log);
        Assert.DoesNotContain("translated", log);
        Assert.Equal(0, factory.Connections);
    }

    [Theory]
    [InlineData("LocalQA", false)]
    [InlineData("Development", true)]
    public async Task Trial_remote_or_non_qa_cannot_change_protocolAsync(string environment, bool loopback)
    {
        using var trial = new TrialFiles("LowerVad");
        using var factory = trial.Create(environment, loopback);
        using var http = await SpeechEndpointTests.SignedInAsync(factory, PlanTier.Free);
        using var model = factory.UpstreamSocket;
        using var socket = await ConnectAsync(factory, http);
        await socket.SendTextAsync("""{"type":"start","sampleRate":16000,"trial":"LowerVad","threshold":0.1}""");
        AssertLiveDetection((await ReceiveAsync(model, "session.update")).GetProperty("session"));
        await model.SendTextAsync(Updated);
        await ReceiveAsync(socket, "ready");
        await FinishLiveAsync(socket, model, 0);
        Assert.False(trial.HasGatewayLog);
    }

    [Fact]
    public async Task Trial_requires_fresh_single_use_matching_instruction_and_numeric_logsAsync()
    {
        using var trial = new TrialFiles("Baseline");
        Assert.Null(LocalSpeechTrace.Open("..", SpeechSide.Desktop, false));
        Assert.Null(LocalSpeechTrace.Open(trial.Key, SpeechSide.Desktop, true));
        await using (var trace = LocalSpeechTrace.Open(trial.Key, SpeechSide.Desktop, false))
        {
            Assert.NotNull(trace);
            trace.Text(SpeechPoint.Display, "privateЖ中", "secret", 7, true);
            trace.Audio(SpeechPoint.Sent, [0, 128, 0, 128]);
            Assert.Null(LocalSpeechTrace.Open(trial.Key, SpeechSide.Desktop, false));
        }
        Assert.Null(LocalSpeechTrace.Open(trial.Key, SpeechSide.Desktop, false));
        var data = await trial.ReadAsync(SpeechSide.Desktop);
        Assert.DoesNotContain("private", data);
        Assert.DoesNotContain("secret", data);
        Assert.Contains("\"cyrillic\":1", data);
        Assert.Contains("\"rms\":32768", data);
        File.SetLastWriteTimeUtc(trial.Control, DateTime.UtcNow.AddMinutes(-3));
        Assert.Null(LocalSpeechTrace.Open(trial.Key, SpeechSide.Gateway, false));
        using var invalid = new TrialFiles("999");
        Assert.Null(LocalSpeechTrace.Open(invalid.Key, SpeechSide.Gateway, false));
    }

    [Fact]
    public void Trial_music_recovery_preserves_cooldown_and_one_attempt_limit()
    {
        var normal = new LiveSwitchPolicy();
        var trial = new LiveSwitchPolicy(allowMusicRecovery: true);
        var audio = new LiveAudioBreak();
        var tone = Tone(12000, 4000);
        for (var i = 0; i < 11; i++)
        {
            audio.Observe(tone);
            Assert.False(trial.ShouldSwitch(audio, false, true));
        }
        audio.Observe(tone);
        Assert.True(normal.WouldMusicBlock(audio, false));
        Assert.False(normal.ShouldSwitch(audio, false, true));
        Assert.True(trial.ShouldSwitch(audio, false, true));
        Assert.True(trial.HasRetriedStall);
        trial.Switched();
        var next = new LiveAudioBreak();
        for (var i = 0; i < 20; i++) next.Observe(tone);
        Assert.False(trial.ShouldSwitch(next, false, true));
    }
}
