using FastTranslation.Core.Audio;
using Xunit;

namespace FastTranslation.Core.Tests.Audio;

public class AudioResamplerTests
{
    private static float[] Constant(int frames, int channels, float value)
    {
        var samples = new float[frames * channels];
        Array.Fill(samples, value);
        return samples;
    }

    private static short Pcm16(ReadOnlySpan<byte> bytes, int index)
    {
        return (short)(bytes[index * 2] | (bytes[index * 2 + 1] << 8));
    }

    [Fact]
    public void Live_speech_lifts_quiet_input_without_inserting_samples_or_changing_standard_audio()
    {
        var live = new AudioResampler(48000, 2, boostQuietSpeech: true);
        var standard = new AudioResampler(48000, 2);
        var input = Constant(480, 2, -0.05f);
        var output = new byte[live.MaxOutputBytes(input.Length)];
        Assert.Equal(320, live.Process(input, output));
        Assert.Equal(-6553, Pcm16(output, 0));
        Assert.Equal(-6553, Pcm16(output, 159));
        Assert.Equal(320, standard.Process(input, output));
        Assert.Equal(-1638, Pcm16(output, 0));
    }

    [Fact]
    public void Live_peaks_are_protected_immediately_then_gain_recovers_across_blocks()
    {
        var live = new AudioResampler(16000, 1, boostQuietSpeech: true);
        var output = new byte[32000];
        Assert.Equal(8, live.Process([0f, 0.5f, -0.95f, 0.05f, 0.05f], output));
        Assert.Equal(0, Pcm16(output, 0));
        Assert.Equal(26214, Pcm16(output, 1));
        Assert.Equal(-31129, Pcm16(output, 2));
        Assert.InRange(Pcm16(output, 3), 1638, 1639);
        Assert.Equal(32000, live.Process(Constant(16000, 1, 0.05f), output));
        Assert.InRange(Pcm16(output, 0), 1638, 1639);
        Assert.InRange(Pcm16(output, 15999), 3270, 3285);
        Assert.Equal(2, live.Flush(output));
        Assert.InRange(Pcm16(output, 0), 3270, 3285);
        Assert.Equal(2, live.Process([0.05f, 0.05f], output));
        Assert.Equal(6553, Pcm16(output, 0));
    }

    [Fact]
    public void Resamples_48k_stereo_to_16k_mono()
    {
        var resampler = new AudioResampler(48000, 2);
        var output = new byte[40000];
        int written = resampler.Process(Constant(48000, 2, 0.5f), output);

        // 1 秒 48k 输入应产出 16000 个 16k 样本 = 32000 字节（插值需要 frame+1，允许 ±2 字节出入）
        Assert.InRange(written, 31996, 32002);
        for (int i = 0; i < written / 2; i++)
        {
            Assert.InRange(Pcm16(output.AsSpan(0, written), i), 16382, 16386);
        }
    }

    [Fact]
    public void MaxOutputBytes_matches_what_a_block_actually_produces()
    {
        // 48k 立体声 100ms 块:4800 帧 → 1600 帧 16k = 3200 字节。
        // 按 MaxOutputBytes 开缓冲既不能截断,也不该像「采样数×6」那样白扔 9 倍内存。
        var resampler = new AudioResampler(48000, 2);
        var output = new byte[resampler.MaxOutputBytes(4800 * 2)];

        int written = resampler.Process(Constant(4800, 2, 0.5f), output);

        Assert.InRange(written, 3196, 3204);
        Assert.InRange(output.Length, 3200, 4096);
    }

    [Fact]
    public void Keeps_remainder_between_blocks()
    {
        var input = Constant(24000, 2, 0.5f);
        var chunked = Run(new AudioResampler(48000, 2), input, chunk: 997);
        var whole = Run(new AudioResampler(48000, 2), input, chunk: input.Length);

        // 分块喂入与整段喂入必须逐字节一致：相位余数必须留在重采样器里，绝不能丢
        Assert.Equal(whole.Length, chunked.Length);
        Assert.True(chunked.AsSpan().SequenceEqual(whole));
    }

    [Fact]
    public void Handles_44100_rate()
    {
        var resampler = new AudioResampler(44100, 2);
        var output = new byte[40000];
        int written = resampler.Process(Constant(44100, 2, 0.25f), output);

        // 44100 → 16000 不是整倍率：1 秒输入应有 16000±1 个样本，值 = 0.25*32767 ≈ 8192
        Assert.InRange(written, 31998, 32002);
        for (int i = 0; i < written / 2; i++)
        {
            Assert.InRange(Pcm16(output.AsSpan(0, written), i), 8190, 8194);
        }
    }

    [Fact]
    public void Downmixes_stereo_by_average()
    {
        var resampler = new AudioResampler(48000, 2);
        var samples = new float[48000 * 2];
        for (int f = 0; f < 48000; f++)
        {
            samples[f * 2] = 1f;
            samples[f * 2 + 1] = 0f;
        }

        var output = new byte[40000];
        int written = resampler.Process(samples, output);

        Assert.InRange(written, 31996, 32002);
        for (int i = 0; i < written / 2; i++)
        {
            Assert.InRange(Pcm16(output.AsSpan(0, written), i), 16382, 16386);
        }
    }

    [Fact]
    public void Flush_emits_the_final_frame()
    {
        var resampler = new AudioResampler(16000, 1);
        var output = new byte[16];
        // 3 帧 16k mono：Process 能插值到 frame 1（需要 frame+1），Flush 按最后一帧保持补出 frame 2
        int written = resampler.Process(Constant(3, 1, 0.5f), output);
        int tail = resampler.Flush(output.AsSpan(written));

        Assert.Equal(4, written);
        Assert.Equal(2, tail);
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(11025)]
    [InlineData(12000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void Interpolation_keeps_the_left_frame_until_the_next_position_passes_it(int rate)
    {
        float[] source = [0, 0, 1, -1, 0.25f, 0.125f, -0.5f];
        var output = Run(new AudioResampler(rate, 1), source, 1);
        Assert.Equal(Run(new AudioResampler(rate, 1), source, source.Length), output);
        Assert.Equal((int)Math.Ceiling(source.Length * 16000d / rate) * 2, output.Length);
        for (var i = 0; i < output.Length / 2; i++)
        {
            var position = i * rate / 16000f;
            var left = (int)position;
            var right = Math.Min(left + 1, source.Length - 1);
            var interpolated = source[left] + (source[right] - source[left]) * (position - left);
            Assert.InRange(Math.Abs(Pcm16(output, i) - (int)Math.Round(interpolated * 32767f)), 0, 1);
        }
    }

    private static byte[] Run(AudioResampler resampler, float[] input, int chunk)
    {
        var buffer = new List<byte>();
        var output = new byte[65536];  // 整段路径一次 Process 产 8000 样本=16000 字节，缓冲必须够大，否则整段被截断、比对失去意义
        for (int offset = 0; offset < input.Length; offset += chunk)
        {
            int count = Math.Min(chunk, input.Length - offset);
            int written = resampler.Process(input.AsSpan(offset, count), output);
            buffer.AddRange(output.AsSpan(0, written).ToArray());
        }

        int tail = resampler.Flush(output);
        buffer.AddRange(output.AsSpan(0, tail).ToArray());
        return [.. buffer];
    }
}
