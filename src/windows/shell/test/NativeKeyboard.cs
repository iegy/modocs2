using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

internal static class NativeKeyboard
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyStroke { public ushort VirtualKey, Scan; public uint Flags, Time; public UIntPtr Extra; }

    [StructLayout(LayoutKind.Explicit,Size=32)] struct InputData { [FieldOffset(0)] public KeyStroke Key; }
    [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Sequential)]
    struct GuiThread { public int Size,Flags; public IntPtr Active,Focus,Capture,Menu,Move,Caret; public Rectangle CaretRect; }
    [DllImport("user32.dll",SetLastError=true)] static extern uint SendInput(uint count,Input[] input,int size);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread,ref GuiThread info);

    internal static void Send(params KeyStroke[] keys) {
        var inputs=new Input[keys.Length];
        for(int index=0;index<keys.Length;index++)
            inputs[index]=new Input {Type=1,Data=new InputData {Key=keys[index]}};
        if(SendInput((uint)inputs.Length,inputs,Marshal.SizeOf(typeof(Input)))!=inputs.Length)
            throw new InvalidOperationException("Windows did not deliver the full keyboard input sequence");
    }

    internal static async Task TypeText(string text,int delayMs=100) {
        foreach(char character in text) {
            Send(new KeyStroke {Scan=character,Flags=4},new KeyStroke {Scan=character,Flags=6});
            // Injected Unicode keystrokes right after a combining mark (an
            // Arabic damma) were intermittently dropped by the Writer engine
            // on CI: "مُستند" saved as "مند". Give the mark time to settle; the
            // underlying behavior is recorded in docs/KNOWN-ISSUES.md.
            bool mark=System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character)==
                System.Globalization.UnicodeCategory.NonSpacingMark;
            if(delayMs>0 || mark) await Task.Delay(mark ? Math.Max(delayMs,300) : delayMs);
        }
    }

    internal static IntPtr FocusedWindow() {
        var info=new GuiThread {Size=Marshal.SizeOf(typeof(GuiThread))};
        return GetGUIThreadInfo(0,ref info) ? info.Focus : IntPtr.Zero;
    }

    internal static bool EditorFocused(DocumentTab tab) {
        IntPtr focus=FocusedWindow();
        return focus==tab.Child || Shell.IsChild(tab.Surface.Handle,focus);
    }
}
