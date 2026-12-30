using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace FastTranslation.Platform.Windows;

/// <summary>T12：通过 RegisterHotKey 在消息专用窗口上注册全局热键。</summary>
public sealed class HotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private const int HotkeyId = 0x5446; // "TF"——由两个 ASCII 字符组成的标识

    private readonly HwndSource _source;
    private uint _modifiers;
    private uint _vk;
    private int _registeredId = -1;

    /// <summary>抑制按住按键产生的重复消息，松开后可立即再次触发。</summary>
    public bool IsAutoRepeatSuppressed { get; init; }

    public bool IsRegistered => _registeredId >= 0;

    public event Action? Pressed;

    private sealed class MessageWindow
    {
        public HwndSource Source { get; }
        public MessageWindow()
        {
            var parameters = new HwndSourceParameters("FT.HotkeySink") { ParentWindow = new IntPtr(-3) }; // HWND_MESSAGE(消息专用窗口)
            Source = new HwndSource(parameters);
        }
    }

    public HotkeyService()
    {
        var sink = new MessageWindow();
        _source = sink.Source;
        _source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && IsRegistered && (int)wParam == _registeredId)
        {
            Pressed?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public bool Register(string hotkey)
    {
        using var change = Prepare(hotkey);
        if (change is null) return false;
        change.Apply();
        return true;
    }

    /// <summary>用另一个消息 ID 先占用新组合键。返回 null 时旧键保持有效。调用方在 UI 线程应用或释放。</summary>
    public PendingChange? Prepare(string hotkey)
    {
        if (!TryParse(hotkey, out var modifiers, out var vk)) return null;
        if (IsRegistered && _modifiers == modifiers && _vk == vk)
            return new PendingChange(this, -1, modifiers, vk);
        var id = _registeredId == HotkeyId ? HotkeyId + 1 : HotkeyId;
        var flags = IsAutoRepeatSuppressed ? modifiers | ModNoRepeat : modifiers;
        return NativeMethods.RegisterHotKey(_source.Handle, id, flags, vk)
            ? new PendingChange(this, id, modifiers, vk) : null;
    }

    /// <summary>保存两个快捷键时，任一冲突或写盘失败都只释放预留的新键。</summary>
    public sealed class PendingChange : IDisposable
    {
        private readonly HotkeyService _owner;
        private readonly uint _modifiers;
        private readonly uint _vk;
        private int _id;

        internal PendingChange(HotkeyService owner, int id, uint modifiers, uint vk) =>
            (_owner, _id, _modifiers, _vk) = (owner, id, modifiers, vk);

        public void Apply()
        {
            if (_id < 0) return;
            _owner.Unregister();
            (_owner._registeredId, _owner._modifiers, _owner._vk) = (_id, _modifiers, _vk);
            _id = -1;
        }

        public void Dispose()
        {
            if (_id >= 0) NativeMethods.UnregisterHotKey(_owner._source.Handle, _id);
            _id = -1;
        }
    }

    public void Unregister()
    {
        if (_registeredId < 0) return;
        NativeMethods.UnregisterHotKey(_source.Handle, _registeredId);
        _registeredId = -1;
    }

    /// <summary>按系统实际注册的修饰键和虚拟键比较，允许别名、不同大小写或不同顺序。</summary>
    public static bool AreEquivalent(string first, string second) =>
        TryParse(first, out var firstMask, out var firstKey)
        && TryParse(second, out var secondMask, out var secondKey)
        && (firstMask, firstKey) == (secondMask, secondKey);

    public static bool TryParse(string text, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var rawPart in text.Split('+', StringSplitOptions.TrimEntries))
        {
            var part = rawPart.ToLowerInvariant();
            switch (part)
            {
                case "ctrl": case "control": modifiers |= 0x0002; break;
                case "alt": modifiers |= 0x0001; break;
                case "shift": modifiers |= 0x0004; break;
                case "win": modifiers |= 0x0008; break;
                default:
                    // WM_HOTKEY 只有一个非修饰键，不能把后输入的键静默覆盖到前一个键上。
                    if (part.Length == 0 || vk != 0) return false;
                    vk = part.Length == 1 && char.IsAsciiLetterOrDigit(part[0])
                        ? char.ToUpperInvariant(part[0])
                        : part switch
                        {
                            "space" => 0x20,
                            "tab" => 0x09,
                            "enter" => 0x0D,
                            _ => ParseNamedKey(part),
                        };
                    if (vk == 0) return false;
                    break;
            }
        }
        // 系统复制键也用于受控的剪贴板兜底，不能被任一全局快捷键截走。
        return vk != 0 && modifiers != 0 && !(modifiers == 0x0002 && vk == 'C');
    }

    private static uint ParseNamedKey(string part)
    {
        // f1..f24、"d1".."d0" 以及纯数字——"f5" 以前会被解析成 F 字母键
        if (part.Length >= 2 && (part[0] == 'f' || part[0] == 'F') &&
            uint.TryParse(part[1..], out var f) && f is >= 1 and <= 24)
        {
            return 0x70 + f - 1; // VK_F1 = 0x70，后续依次加一
        }
        if (part.Length == 2 && part[0] == 'd' && char.IsAsciiDigit(part[1]))
        {
            return part[1]; // VK_D0..VK_D9 就是 ASCII 数字键本身
        }
        return 0;
    }

    public void Dispose()
    {
        Unregister();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
