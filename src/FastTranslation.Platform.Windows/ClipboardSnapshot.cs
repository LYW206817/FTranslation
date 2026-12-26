using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace FastTranslation.Platform.Windows;

internal static class ClipboardSnapshot
{
    // 取词在 UI 线程备份，不为大型文件或多份位图无限分配内存。
    private const int MaxBytes = 128 * 1024 * 1024;

    internal static DataObject? Capture(string[] formats) => Capture(formats, ReadBytes);

    internal static DataObject? Capture(string[] formats, Func<uint, int, byte[]?> readBytes)
    {
        var snapshot = new DataObject();
        var remaining = MaxBytes;
        foreach (var source in formats)
        {
            // CF_BITMAP 是 GDI 句柄。只保存位图字节，Windows 可从 DIB 合成它。
            if (source == DataFormats.Bitmap && formats.Contains(DataFormats.Dib)) continue;
            var format = source == DataFormats.Bitmap ? DataFormats.Dib : source;
            var id = (uint)DataFormats.GetDataFormat(format).Id;
            // 调色板、图元文件及私有句柄不是 HGLOBAL，不可交给 GlobalLock。
            if (id is 2 or 3 or 9 or 14 or (> 17 and < 0xC000)) return null;
            var bytes = readBytes(id, remaining);
            if (bytes is null) return null;
            remaining -= bytes.Length;
            snapshot.SetData(format, new MemoryStream(bytes, writable: false), autoConvert: false);
        }
        return snapshot;
    }

    private static byte[]? ReadBytes(uint id, int remaining)
    {
        // 只复制 HGLOBAL 原始数据，不反序列化其他程序放入剪贴板的对象。
        var handle = NativeMethods.GetClipboardData(id);
        if (handle == IntPtr.Zero) return null;
        var size = NativeMethods.GlobalSize(handle);
        if (size == 0 || size > (nuint)remaining) return null;
        var ptr = NativeMethods.GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { NativeMethods.GlobalUnlock(handle); }
    }
}
