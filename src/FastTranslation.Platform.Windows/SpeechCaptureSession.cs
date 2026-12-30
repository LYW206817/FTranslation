using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using FastTranslation.Core.Audio;
using CaptureFormat = FastTranslation.Platform.Windows.WasapiLoopbackCapture.CaptureFormat;

namespace FastTranslation.Platform.Windows;

internal interface ILoopbackCapture : IDisposable
{
    event Action<CaptureFormat>? Started;
    event Action<byte[]>? DataAvailable;
    event Action? DeviceInvalidated;
    event Action<Exception>? Failed;
    void Start();
}

/// <summary>
/// 一轮语音独占采集设备、重采样器和换设备的等待。输出为 16 kHz 单声道 PCM16，
/// 回调必须同步消费。结束时先交付最后几个样本，再异步等待设备线程退出。
/// </summary>
public sealed class SpeechCaptureSession : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly bool _boost;
    private readonly Action<ReadOnlySpan<byte>> _deliver;
    private readonly Func<ILoopbackCapture> _create;
    private readonly Func<CancellationToken, Task> _waitForDevice;
    private ILoopbackCapture? _active;
    private AudioResampler? _resampler;
    private CaptureFormat? _format;
    private Task _rebinding = Task.CompletedTask;
    private Task? _ending;
    private bool _started;

    /// <summary>给音频引擎 1.5 秒切换默认端点。结束会话会立即取消这段等待。</summary>
    public SpeechCaptureSession(bool boostQuietSpeech, Action<ReadOnlySpan<byte>> deliver)
        : this(boostQuietSpeech, deliver, () => new WasapiLoopbackCapture(), token => Task.Delay(1500, token))
    {
    }

    internal SpeechCaptureSession(bool boostQuietSpeech, Action<ReadOnlySpan<byte>> deliver,
        Func<ILoopbackCapture> create, Func<CancellationToken, Task> waitForDevice)
    {
        _boost = boostQuietSpeech;
        _deliver = deliver;
        _create = create;
        _waitForDevice = waitForDevice;
    }

    /// <summary>初次启动或换设备失败，调用者负责调度到 UI 线程并核对会话。</summary>
    public event Action<Exception>? Failed;

    /// <summary>启动这轮采集。设备失效时内部重建一次，外部无需再次启动。</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_ending is not null, this);
            if (_started) return;
            _started = true;
            OpenDevice();
        }
    }

    private void OpenDevice()
    {
        var device = _create();
        _active = device;
        device.Started += format =>
        {
            lock (_gate)
            {
                if (device != _active) return;
                _format = format;
                _resampler = new AudioResampler(format.SampleRate, format.Channels, _boost);
            }
        };
        device.DataAvailable += block => Process(device, block);
        device.DeviceInvalidated += () =>
        {
            lock (_gate)
            {
                if (device != _active) return;
                Detach();
                _rebinding = RebindAsync(device);
            }
        };
        device.Failed += error =>
        {
            lock (_gate)
            {
                if (device == _active) Failed?.Invoke(error);
            }
        };
        device.Start();
    }

    private async Task RebindAsync(ILoopbackCapture stale)
    {
        try
        {
            // Dispose 会等待采集线程退出，不可在采集回调或 UI 线程里直接调用。
            await Task.WhenAll(Task.Run(stale.Dispose), _waitForDevice(_stop.Token)).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_stop.IsCancellationRequested) OpenDevice();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_stop.IsCancellationRequested) Failed?.Invoke(error);
        }
    }

    private void Process(ILoopbackCapture device, byte[] block)
    {
        // 判断设备、推进相位和交付音频必须与 Detach 串行，不能在 Flush 后又追加旧包。
        lock (_gate)
        {
            if (device != _active || _format is not { } format || _resampler is not { } resampler) return;
            var samples = Decode(block, format);
            var output = new byte[resampler.MaxOutputBytes(samples.Length)];
            var written = resampler.Process(samples, output);
            if (written > 0) _deliver(output.AsSpan(0, written));
        }
    }

    private static ReadOnlySpan<float> Decode(ReadOnlySpan<byte> block, CaptureFormat format)
    {
        var width = format.BitsPerSample / 8;
        if (block.Length % (width * format.Channels) != 0)
            throw new InvalidDataException("Incomplete WASAPI frame.");
        if (format.IsFloat) return MemoryMarshal.Cast<byte, float>(block);

        var samples = new float[block.Length / width];
        for (var i = 0; i < samples.Length; i++, block = block[width..])
        {
            // 扩展格式的有效位左对齐，24 位装在 32 位容器里也按容器宽度归一化。
            samples[i] = width switch
            {
                2 => BinaryPrimitives.ReadInt16LittleEndian(block) / 32768f,
                3 => ((block[0] << 8) | (block[1] << 16) | (block[2] << 24)) / 2147483648f,
                4 => BinaryPrimitives.ReadInt32LittleEndian(block) / 2147483648f,
                _ => throw new NotSupportedException("Unsupported PCM width."),
            };
        }
        return samples;
    }

    private void Detach()
    {
        _active = null;
        _format = null;
        var resampler = _resampler;
        _resampler = null;
        if (resampler is null) return;
        // 每块已按上界完整排空。最低 8 kHz 只会剩余最后一个插值区间。
        Span<byte> tail = stackalloc byte[16];
        var count = resampler.Flush(tail);
        if (count > 0) _deliver(tail[..count]);
    }

    /// <summary>返回等待任务前已完成最后一块交付，协调器此时即可发送 stop。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_ending is not null) return new ValueTask(_ending);
            var device = _active;
            _stop.Cancel();
            Detach();
            _ending = ReleaseAsync(device);
            return new ValueTask(_ending);
        }
    }

    private async Task ReleaseAsync(ILoopbackCapture? device)
    {
        try
        {
            await _rebinding.ConfigureAwait(false);
            if (device is not null) await Task.Run(device.Dispose).ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
