using FastTranslation.Server.Domain;
using Xunit;

namespace FastTranslation.Server.Tests;

/// <summary>语音额度折算的纯逻辑测试(v81)。</summary>
public sealed class SpeechQuotaTests
{
    [Theory]
    [InlineData(1_000, 20, 10, 1_800, 50)]     // 剩余 1,000 字符 = 50 秒
    [InlineData(1_000_000, 20, 10, 1_800, 1_800)] // 额度充足时被单会话硬顶截断
    [InlineData(0, 20, 10, 1_800, 10)]         // 极端情况也保底 MinSeconds(调用方已预检)
    public void SessionSeconds_never_exceeds_quota_or_the_hard_cap(
        int remainingChars, int charsPerSecond, int minSeconds, int maxSeconds, int expected)
    {
        Assert.Equal(expected, SpeechQuota.SessionSeconds(remainingChars, charsPerSecond, minSeconds, maxSeconds));
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(-1, 20)]
    public void SessionSeconds_rejects_invalid_arguments(int remainingChars, int charsPerSecond)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => SpeechQuota.SessionSeconds(remainingChars, charsPerSecond, 10, 1_800));
    }
}
