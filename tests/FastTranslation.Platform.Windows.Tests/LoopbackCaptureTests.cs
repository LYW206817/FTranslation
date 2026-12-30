using Xunit;
using static FastTranslation.Platform.Windows.WasapiLoopbackCapture;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class LoopbackCaptureTests
{
    [Fact]
    public void An_empty_buffer_between_videos_does_not_stop_the_capture_loop()
    {
        Assert.Equal(PacketAction.Wait, PacketState(0x08890001, "GetBuffer"));
        Assert.Equal(PacketAction.Read, PacketState(0, "GetBuffer"));
    }

    [Theory]
    [InlineData(unchecked((int)0x88890004))]
    [InlineData(unchecked((int)0x88890026))]
    public void Invalidated_device_or_resources_trigger_capture_rebind(int result)
    {
        Assert.Equal(PacketAction.Rebind, PacketState(result, "GetNextPacketSize"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Release_failure_keeps_the_packet_but_failed_acquisition_does_not_invent_one(bool acquired)
    {
        using var capture = new WasapiLoopbackCapture();
        using var ready = new AutoResetEvent(true);
        var delivered = new List<byte[]>();
        capture.DataAvailable += delivered.Add;
        Assert.True(capture.CaptureLoop(new LastPacket(acquired), ready, 2));
        if (acquired) Assert.Equal(new byte[4], Assert.Single(delivered));
        else Assert.Empty(delivered);
    }

    private sealed class LastPacket(bool acquired) : NativeMethodsAudio.IAudioCaptureClient
    {
        public int GetBuffer(out IntPtr data, out int frames, out int flags, out long position, out long qpc)
        {
            data = IntPtr.Zero;
            frames = 2;
            flags = NativeMethodsAudio.AUDCLNT_BUFFERFLAGS_SILENT;
            position = qpc = 0;
            return acquired ? 0 : NativeMethodsAudio.AUDCLNT_E_DEVICE_INVALIDATED;
        }

        public int ReleaseBuffer(int frames) => NativeMethodsAudio.AUDCLNT_E_RESOURCES_INVALIDATED;

        public int GetNextPacketSize(out int frames)
        {
            frames = 2;
            return 0;
        }
    }

    [Fact]
    public void Unexpected_failure_reaches_the_error_handler_instead_of_a_normal_exit()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
            PacketState(unchecked((int)0x88890010), "ReleaseBuffer"));
        Assert.Contains("ReleaseBuffer", failure.Message);
    }
}
