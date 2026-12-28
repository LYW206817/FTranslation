using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace FastTranslation.Platform.Windows;

/// <summary>写回只操作已有焦点，不主动激活或寻址其他编辑器。</summary>
internal interface IWriteBackInput
{
    nint Foreground { get; }
    AutomationElement? Focus { get; }
    uint Send(NativeMethods.INPUT[] inputs);
}

internal sealed class WriteBackInput : IWriteBackInput
{
    public nint Foreground => NativeMethods.GetForegroundWindow();
    public AutomationElement? Focus => AutomationElement.FocusedElement;

    public uint Send(NativeMethods.INPUT[] inputs) =>
        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
}
