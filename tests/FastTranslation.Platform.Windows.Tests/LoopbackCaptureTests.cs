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

    [Fact]
    public void Unexpected_failure_reaches_the_error_handler_instead_of_a_normal_exit()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
            PacketState(unchecked((int)0x88890010), "ReleaseBuffer"));
        Assert.Contains("ReleaseBuffer", failure.Message);
    }
}
