using System.IO;
using System.Text;
using FastTranslation.Core;
using FastTranslation.Core.Speech;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class SpeechHistoryStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ft-speech-test-").FullName;
    private readonly Guid _owner = Guid.NewGuid();
    private const string Server = "https://example.invalid";
    private SpeechHistoryStore Open() => new(Server, _owner, _root);

    [Fact]
    public void UnidentifiedUsersCannotShareOneHistoryDirectory() =>
        Assert.Throws<ArgumentException>(() => new SpeechHistoryStore(Server, Guid.Empty, _root));

    [Fact]
    public void LockedSettingsDoNotReenableRecordingOrOverwriteTheSavedChoice()
    {
        var service = new SettingsService(_root);
        service.Save(new AppSettings { IsSpeechHistoryEnabled = false, SpeechHotkey = "Ctrl+Alt+K" });
        var path = Path.Combine(_root, "settings.json");
        AppSettings fallback;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            fallback = service.Load();
        Assert.False(fallback.IsSpeechHistoryEnabled);
        Assert.False(service.TrySave(fallback));
        var loaded = service.Load();
        Assert.False(loaded.IsSpeechHistoryEnabled);
        Assert.Equal("Ctrl+Alt+K", loaded.SpeechHotkey);
        Assert.True(service.TrySave(loaded));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingTheOptInWhileAwaitingTheFinalCaptionCancelsOnlyThatRoundAsync(bool discard)
    {
        var store = Open();
        await store.SaveAsync(Entry(1), default);
        using var text = new SpeechTranscriptService(new(16000, Mode: SpeechMode.Standard));
        var session = new SpeechHistorySession(SpeechMode.Standard, "zh");
        session.BeginPart(text);
        text.SubmitCaption(1, "A draft", "", false);
        session.StopClock();
        using var saving = new CancellationTokenSource();
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = store.SaveAfterAsync(session, tail.Task, saving.Token);
        Assert.False(write.IsCompleted);
        if (discard) saving.Cancel();
        text.SubmitCaption(1, "A final line", "确认的尾句", true);
        tail.SetResult();
        if (discard) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        else Assert.True(await write);
        Assert.Equal(discard ? 1 : 2, (await store.FindAsync("", null, 3, default)).Items.Count);
        Assert.Single((await store.FindAsync("Title 1", null, 3, default)).Items);
        Assert.Equal(!discard, (await store.FindAsync("确认的尾句", null, 3, default)).Items.Count == 1);
    }

    [Fact]
    public async Task NextPageDoesNotReopenPriorPageAndHandlesUnreadableItemsAsync()
    {
        var store = Open();
        for (var i = 1; i <= 7; i++) await store.SaveAsync(Entry(i), default);
        var all = Directory.GetFiles(_root, "*.fttext", SearchOption.AllDirectories).OrderDescending(StringComparer.Ordinal).ToArray();
        await File.WriteAllBytesAsync(all[1], [0, 1]);
        var first = await store.FindAsync("", null, 3, default);
        Assert.Equal(["Title 7", "Title 5", "Title 4"], first.Items.Select(x => x.Title));
        Assert.Equal(1, first.Unreadable);
        using var busy = File.Open(all[0], FileMode.Open, FileAccess.Read, FileShare.None);
        var second = await store.FindAsync("", first.Next, 3, default);
        Assert.Equal(["Title 3", "Title 2", "Title 1"], second.Items.Select(x => x.Title));
        Assert.Equal(0, second.Unreadable);
        Assert.False(second.HasMore);
    }

    [Fact]
    public async Task ProtectsTextSurvivesRestartAndIsolatesServerAndAccountAsync()
    {
        var entry = Entry(0);
        await Open().SaveAsync(entry, default);
        var path = Assert.Single(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories));
        var disk = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
        Assert.DoesNotContain(entry.Title, disk, StringComparison.Ordinal);
        Assert.DoesNotContain("sample-sentence", disk, StringComparison.Ordinal);
        var reopened = new SpeechHistoryStore(Server + "/", _owner, _root);
        var recent = await reopened.FindAsync("", null, 3, default);
        var actual = await reopened.ReadAsync(Assert.Single(recent.Items), default);
        Assert.Equal(entry.Lines, actual.Lines);
        Assert.Equal(entry.Title, actual.Title);
        var other = new SpeechHistoryStore(Server, Guid.NewGuid(), _root);
        var otherServer = new SpeechHistoryStore("https://other.invalid", _owner, _root);
        Assert.Empty((await other.FindAsync("", null, 3, default)).Items);
        Assert.Empty((await otherServer.FindAsync("", null, 3, default)).Items);
    }

    [Fact]
    public async Task LatestThreeSearchBothLanguagesRenameDeleteAndSkipBrokenRecordsAsync()
    {
        var store = Open();
        for (var n = 0; n < 5; n++) await store.SaveAsync(Entry(n), default);
        var page = await store.FindAsync("", null, 3, default);
        Assert.True(page.HasMore);
        Assert.Equal(["Title 4", "Title 3", "Title 2"], page.Items.Select(x => x.Title));
        Assert.Equal(2, (await store.FindAsync("", page.Next, 3, default)).Items.Count);
        var item = Assert.Single((await store.FindAsync("SAMPLE-sentence 3", null, 4, default)).Items);
        Assert.Equal(item.Id, Assert.Single((await store.FindAsync("段落 3", null, 4, default)).Items).Id);
        await store.RenameAsync(item, "A better name", default);
        var updated = Assert.Single((await Open().FindAsync("better", null, 4, default)).Items);
        Assert.Equal(item.StartedAt, updated.StartedAt);
        await store.DeleteAsync(item, default);
        Assert.Empty((await store.FindAsync("better", null, 4, default)).Items);
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.RenameAsync(item, "cannot restore", default));
        var damaged = Directory.EnumerateFiles(_root, "*.fttext", SearchOption.AllDirectories).First();
        await File.WriteAllBytesAsync(damaged, [0x22, 0xFF]);
        var surviving = await Open().FindAsync("", null, 12, default);
        Assert.Equal(1, surviving.Unreadable);
        Assert.Equal(3, surviving.Items.Count);
    }

    [Fact]
    public async Task CancellationAndEmptyTextDoNotProduceFilesAsync()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Open().SaveAsync(Entry(0), stop.Token));
        await Open().SaveAsync(Entry(0) with { Lines = [] }, default);
        Assert.Empty(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task HistoryUsesTheActiveProfileAndSurvivesRelaunchAsync()
    {
        var profile = new SettingsService(Path.Combine(_root, "profileA"));
        var other = new SettingsService(Path.Combine(_root, "profileB"));
        var id = Guid.NewGuid();
        SpeechHistoryStore History(SettingsService settings) => new("https://test.invalid", id, settings.DirectoryPath);
        await History(profile).SaveAsync(Entry(2), default);
        Assert.Empty((await History(other).FindAsync("", null, 3, default)).Items);
        Assert.Single((await History(new SettingsService(profile.DirectoryPath)).FindAsync("", null, 3, default)).Items);
    }

    [Fact]
    public void FailedOptOutRemainsOffInMemoryAndCanBeRetried()
    {
        var profile = new SettingsService(_root);
        var settings = profile.Load();
        profile.Save(settings);
        using (File.Open(Path.Combine(_root, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            settings.IsSpeechHistoryEnabled = false;
            Assert.False(profile.TrySave(settings));
            Assert.False(settings.IsSpeechHistoryEnabled);
            Assert.True(profile.Load().IsSpeechHistoryEnabled);
        }
        Assert.True(profile.TrySave(settings));
        Assert.False(profile.Load().IsSpeechHistoryEnabled);
    }

    [Fact]
    public void DefaultOnAndLocalOptOutSurviveSettingsReload()
    {
        var service = new SettingsService(_root);
        var preferences = service.Load();
        Assert.True(preferences.IsSpeechHistoryEnabled);
        preferences.IsSpeechHistoryEnabled = false;
        service.Save(preferences);
        Assert.False(service.Load().IsSpeechHistoryEnabled);
    }

    private static SpeechRecord Entry(int i) => new(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddMinutes(i),
        TimeSpan.FromSeconds(20), SpeechMode.Live, "zh", $"Title {i}",
        [new(TimeSpan.Zero, $"sample-sentence {i}", $"段落 {i}", false)]);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
