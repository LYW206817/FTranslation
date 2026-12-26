using System.IO;
using System.Windows;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class ClipboardSnapshotTests
{
    [Fact]
    public void MultipleFormatsAreReadBeforeCopyAndOnlyOneDibIsStored()
    {
        var reads = new List<uint>();
        var snapshot = ClipboardSnapshot.Capture([DataFormats.UnicodeText, DataFormats.Bitmap, DataFormats.Dib],
            (id, _) =>
            {
                reads.Add(id);
                return [(byte)id, 0];
            });

        Assert.NotNull(snapshot);
        Assert.Equal([13u, 8u], reads);
        var saved = Assert.IsType<MemoryStream>(snapshot.GetData(DataFormats.UnicodeText, autoConvert: false));
        Assert.Equal(new byte[] { 13, 0 }, saved.ToArray());
        Assert.False(saved.CanWrite);
    }

    [Fact]
    public void CannotReadOneFormat_RejectsPartialBackup()
    {
        var snapshot = ClipboardSnapshot.Capture([DataFormats.UnicodeText, DataFormats.FileDrop],
            (id, _) => id == 13 ? [65, 0, 0, 0] : null);
        Assert.Null(snapshot);
    }

    [Fact]
    public void MetafileHandleIsNeverReadAsMemory()
    {
        Assert.Null(ClipboardSnapshot.Capture([DataFormats.EnhancedMetafile],
            (_, _) => throw new InvalidOperationException()));
    }
}
