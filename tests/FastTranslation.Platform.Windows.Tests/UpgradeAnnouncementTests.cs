using FastTranslation.Core;
using Microsoft.Win32;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class UpgradeAnnouncementTests : IDisposable
{
    private static readonly ReleaseVersion Current = ReleaseVersion.Parse("1.5.16+build.24");
    private const string Upgrade = "1.5.15|1.5.16";
    private readonly string _location = $@"Software\FastTranslation.AnnouncementTests.{Guid.NewGuid():N}";
    private readonly RegistryKey _hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
    private readonly RegistryKey _key;

    public UpgradeAnnouncementTests() => _key = _hive.CreateSubKey(_location);

    public void Dispose()
    {
        _key.Dispose();
        _hive.DeleteSubKey(_location, throwOnMissingSubKey: false);
        _hive.Dispose();
    }

    private UpgradeAnnouncement? Prepare(bool canInterrupt = true) =>
        UpgradeAnnouncement.TryPrepare(Current, canInterrupt, _location);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1.5.16")]
    [InlineData("invalid|1.5.16")]
    [InlineData("1.5.15|1.5.16|1.5.16")]
    [InlineData("0.0.0|1.5.16")]
    [InlineData("1.5.16.0|1.5.16")]
    [InlineData("1.6.0|1.5.16")]
    [InlineData("1.5.15|1.5.17")]
    [InlineData("1.5.13|1.5.15")]
    public void NoAnnouncementForFreshInstallRepairRollbackOrWrongBuild(string? pending)
    {
        if (pending is not null) _key.SetValue("Pending", pending);
        using var announcement = Prepare();
        Assert.Null(announcement);
        Assert.Null(_key.GetValue("Shown"));
    }

    [Fact]
    public void OlderProcessCannotTakeTheIncomingRelease()
    {
        _key.SetValue("Pending", "1.5.16|1.6.0");
        using var announcement = Prepare();
        Assert.Null(announcement);
        Assert.Equal("1.5.16|1.6.0", _key.GetValue("Pending"));
    }

    [Theory]
    [InlineData("1.5.15|1.5.16", null)]
    [InlineData("1.5.9|1.5.16.0", "1.5.9")]
    [InlineData("1.4.99|1.5.16", "1.4.99")]
    public void FirstUpgradeAndSkippedVersionsShowOnce(string receipt, string? last)
    {
        _key.SetValue("Pending", receipt);
        if (last is not null) _key.SetValue("Shown", last);
        using var announcement = Prepare();
        Assert.NotNull(announcement);
        Assert.Equal(receipt, _key.GetValue("Pending"));
        Assert.Equal(last, _key.GetValue("Shown"));
        announcement.ConfirmDisplayed();
        Assert.Null(_key.GetValue("Pending"));
        Assert.Equal("1.5.16", _key.GetValue("Shown"));
        using var again = Prepare();
        Assert.Null(again);
        _key.SetValue("Pending", receipt);
        using var replay = Prepare();
        Assert.Null(replay);
        Assert.Null(_key.GetValue("Pending"));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "1.5.16")]
    [InlineData(true, "1.6.0")]
    public void QuietStartupOrAlreadyShownDoesNotPromptLater(bool canInterrupt, string? last)
    {
        _key.SetValue("Pending", Upgrade);
        if (last is not null) _key.SetValue("Shown", last);
        using var announcement = Prepare(canInterrupt);
        Assert.Null(announcement);
        Assert.Null(_key.GetValue("Pending"));
        Assert.Equal(last, _key.GetValue("Shown"));
    }

    [Fact]
    public void InterruptedBeforePresentationCanRetryButConcurrentWindowsCannotConsume()
    {
        _key.SetValue("Pending", Upgrade);
        using (var first = Prepare())
        {
            Assert.NotNull(first);
            using var concurrent = Prepare();
            using var background = Prepare(canInterrupt: false);
            Assert.Null(concurrent);
            Assert.Null(background);
        }
        Assert.Equal(Upgrade, _key.GetValue("Pending"));
        Assert.Null(_key.GetValue("Shown"));
        using var retry = Prepare();
        Assert.NotNull(retry);
        retry.ConfirmDisplayed();
        Assert.Equal("1.5.16", _key.GetValue("Shown"));
        Assert.Null(_key.GetValue("Pending"));
    }

    [Fact]
    public void LateConfirmationCannotOverwriteAnotherUpgrade()
    {
        _key.SetValue("Pending", Upgrade);
        using var old = Prepare();
        Assert.NotNull(old);
        _key.SetValue("Pending", "1.5.16|1.6.0");
        old.ConfirmDisplayed();
        Assert.Equal("1.5.16|1.6.0", _key.GetValue("Pending"));
        Assert.Null(_key.GetValue("Shown"));
    }

    [Fact]
    public void AbandonedWindowCannotConfirmAfterAnotherWindowTookOver()
    {
        _key.SetValue("Pending", Upgrade);
        var old = Prepare();
        Assert.NotNull(old);
        old.Dispose();
        using var retry = Prepare();
        Assert.NotNull(retry);
        old.ConfirmDisplayed();
        Assert.Null(_key.GetValue("Shown"));
        Assert.Equal(Upgrade, _key.GetValue("Pending"));
        _key.SetValue("Shown", "1.6.0");
        retry.ConfirmDisplayed();
        Assert.Equal("1.6.0", _key.GetValue("Shown"));
        Assert.Null(_key.GetValue("Pending"));
    }
}
