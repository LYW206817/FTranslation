using System.Buffers.Binary;
using System.IO;
using System.Collections.Concurrent;
using FastTranslation.Platform.Windows;
using Xunit;
using CaptureFormat = FastTranslation.Platform.Windows.WasapiLoopbackCapture.CaptureFormat;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class SpeechCaptureSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(16, false)]
    [InlineData(24, false)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public async Task Each_mix_format_produces_the_same_mono_pcm_including_the_tail(int bits, bool floating)
    {
        var device = new Endpoint(new(16000, 2, bits, floating));
        var audio = new List<byte>();
        var session = new SpeechCaptureSession(false, pcm => audio.AddRange(pcm), () => device, NoRebind);
        session.Start();
        var input = new List<byte>();
        foreach (short sample in new short[] { 16384, 16384, -16384, -16384, -8192, 8192, 4096, 4096 })
        {
            if (floating) input.AddRange(BitConverter.GetBytes(sample / 32768f));
            else input.AddRange(BitConverter.GetBytes(sample << 16).Skip(4 - bits / 8));
        }
        device.Deliver([.. input]);
        await session.DisposeAsync();
        device.Deliver([.. input]);
        Assert.Equal(new short[] { 16384, -16384, 0, 4096 },
            audio.Chunk(2).Select(bytes => BinaryPrimitives.ReadInt16LittleEndian(bytes)));
        Assert.Equal(1, device.Disposals);
    }

    [Fact]
    public async Task Rebinding_is_local_to_a_session_and_old_callbacks_never_reenter()
    {
        var old = new Endpoint(new(16000, 1, 16, false));
        var fresh = new Endpoint(new(16000, 1, 16, false));
        var oldBytes = 0;
        var freshBytes = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new SpeechCaptureSession(false, pcm => oldBytes += pcm.Length, () => old, async token =>
        {
            waiting.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
        });
        first.Start();
        old.Deliver([1, 0, 2, 0]);
        old.Invalidate();
        old.Invalidate();
        await waiting.Task.WaitAsync(Timeout);
        await first.DisposeAsync().AsTask().WaitAsync(Timeout);

        var second = new SpeechCaptureSession(false, pcm => freshBytes += pcm.Length, () => fresh, NoRebind);
        second.Start();
        old.Deliver([1, 0]);
        old.Invalidate();
        old.Fail();
        fresh.Deliver([3, 0, 4, 0]);
        await second.DisposeAsync();
        Assert.Equal((4, 4), (oldBytes, freshBytes));
        Assert.Equal((1, 1), (old.Starts, fresh.Starts));
        Assert.Equal((1, 1), (old.Disposals, fresh.Disposals));
    }

    [Fact]
    public async Task A_duplicate_device_event_restarts_only_once_and_keeps_the_prior_tail()
    {
        var old = new Endpoint(new(16000, 1, 16, false));
        var fresh = new Endpoint(new(16000, 1, 16, false));
        var queue = new ConcurrentQueue<Endpoint>([old, fresh]);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new List<byte>();
        var errors = new List<Exception>();
        await using var session = new SpeechCaptureSession(false, data => output.AddRange(data),
            () => queue.TryDequeue(out var capture) ? capture : throw new InvalidOperationException(),
            token => ready.Task.WaitAsync(token));
        session.Failed += errors.Add;
        session.Start();
        old.Deliver([1, 0, 2, 0]);
        old.Invalidate();
        old.Invalidate();
        ready.TrySetResult();
        await fresh.StartedSignal.Task.WaitAsync(Timeout);
        old.Fail();
        old.Deliver([8, 0]);
        fresh.Deliver([3, 0, 4, 0]);
        await session.DisposeAsync();
        Assert.Equal(new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 }, output);
        Assert.Empty(errors);
        Assert.Equal(1, old.Disposals);
        Assert.Equal(1, fresh.Disposals);
    }

    [Fact]
    public async Task Stopping_while_a_packet_is_being_delivered_drains_the_tail_exactly_once()
    {
        var device = new Endpoint(new(16000, 1, 16, false));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var output = new ConcurrentQueue<int>();
        var session = new SpeechCaptureSession(false, data =>
        {
            if (entered.TrySetResult()) Assert.True(resume.Wait(Timeout));
            output.Enqueue(BinaryPrimitives.ReadInt16LittleEndian(data));
        }, () => device, NoRebind);
        session.Start();
        var writing = Task.Run(() => device.Deliver([1, 0, 2, 0]));
        await entered.Task.WaitAsync(Timeout);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = Task.Run(async () =>
        {
            stopping.SetResult();
            await session.DisposeAsync();
        });
        await stopping.Task.WaitAsync(Timeout);
        resume.Set();
        await Task.WhenAll(writing, stopped).WaitAsync(Timeout);
        device.Deliver([3, 0]);
        Assert.Equal([1, 2], output);
    }

    [Fact]
    public void Only_declared_pcm_or_ieee_mix_formats_with_complete_frames_are_accepted()
    {
        var pcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        var ieee = new Guid("00000003-0000-0010-8000-00aa00389b71");
        Assert.Equal(new CaptureFormat(48000, 2, 32, false), WasapiLoopbackCapture.ParseFormat(-2, 48000, 2, 32, 8, pcm));
        Assert.Equal(new CaptureFormat(44100, 1, 32, true), WasapiLoopbackCapture.ParseFormat(-2, 44100, 1, 32, 4, ieee));
        Assert.Throws<NotSupportedException>(() => WasapiLoopbackCapture.ParseFormat(-2, 48000, 2, 32, 8, Guid.Empty));
        Assert.Throws<NotSupportedException>(() => WasapiLoopbackCapture.ParseFormat(1, 16000, 2, 16, 2, null));
        Assert.Throws<NotSupportedException>(() => WasapiLoopbackCapture.ParseFormat(3, 16000, 2, 16, 4, null));
        Assert.Throws<NotSupportedException>(() => WasapiLoopbackCapture.ParseFormat(6, 16000, 1, 16, 2, null));
    }

    private static Task NoRebind(CancellationToken token) => throw new InvalidOperationException("Unexpected rebind");

    private sealed class Endpoint(CaptureFormat format) : ILoopbackCapture
    {
        internal int Starts;
        internal int Disposals;
        internal readonly TaskCompletionSource StartedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action<CaptureFormat>? Started;
        public event Action<byte[]>? DataAvailable;
        public event Action? DeviceInvalidated;
        public event Action<Exception>? Failed;

        public void Start()
        {
            Starts++;
            Started?.Invoke(format);
            StartedSignal.TrySetResult();
        }

        internal void Deliver(byte[] block) => DataAvailable?.Invoke(block);
        internal void Invalidate() => DeviceInvalidated?.Invoke();
        internal void Fail() => Failed?.Invoke(new IOException("stale"));
        public void Dispose() => Disposals++;
    }
}
