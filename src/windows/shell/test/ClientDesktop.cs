using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

// The hosted Windows 11 image can display its first-run privacy page over the
// default desktop. Give the test real pointer/keyboard input on WinSta0 without
// changing Windows setup or consenting to anything on the original desktop.
public static class ClientDesktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Startup {
        public int size; public string reserved, desktop, title;
        public int x, y, width, height, charsX, charsY, fill, flags;
        public short show, reservedLength;
        public IntPtr reservedBytes, stdin, stdout, stderr;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public IntPtr process, thread; public uint pid, tid; }
    [DllImport("user32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
    static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
    [DllImport("user32.dll", SetLastError=true)] static extern IntPtr OpenInputDesktop(int flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError=true)] static extern bool SwitchDesktop(IntPtr desktop);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CreateProcess(string exe, StringBuilder command, IntPtr sa, IntPtr ta, bool inherit,
        uint flags, IntPtr environment, string cwd, ref Startup startup, out ProcessInfo process);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process, out int code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

    public static int Run(string exe, string script, string work, bool serverSmoke)
    {
        IntPtr previous = OpenInputDesktop(0, false, 0x100);
        if (previous == IntPtr.Zero) throw new Win32Exception();
        string name = "MoDocsTest" + Guid.NewGuid().ToString("N");
        IntPtr desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x1C7, IntPtr.Zero);
        try {
            if (desktop == IntPtr.Zero || !SwitchDesktop(desktop)) throw new Win32Exception();
            var startup = new Startup { size = Marshal.SizeOf(typeof(Startup)), desktop = @"winsta0\" + name };
            var cmd = new StringBuilder("\"" + exe + "\" -NoProfile -NonInteractive -File \"" + script + "\" -Work \"" + work.TrimEnd('\\') + "\" -OnTestDesktop" + (serverSmoke ? " -ServerSmoke" : ""));
            ProcessInfo child;
            if (!CreateProcess(exe, cmd, IntPtr.Zero, IntPtr.Zero, true, 0, IntPtr.Zero, null, ref startup, out child))
                throw new Win32Exception();
            try {
                // Both mixed suites and the Writer checks share this desktop.
                // Their own per-phase deadlines still apply inside client.ps1.
                uint desktopDeadlineMs = (uint)TimeSpan.FromMinutes(22).TotalMilliseconds;
                if (WaitForSingleObject(child.process, desktopDeadlineMs) != 0) {
                    using (var process = System.Diagnostics.Process.GetProcessById((int)child.pid)) process.Kill(true);
                    throw new TimeoutException("Client desktop test did not exit");
                }
                int code;
                if (!GetExitCodeProcess(child.process, out code)) throw new Win32Exception();
                return code;
            } finally { CloseHandle(child.thread); CloseHandle(child.process); }
        } finally {
            bool restored = SwitchDesktop(previous);
            if (desktop != IntPtr.Zero) CloseDesktop(desktop);
            CloseDesktop(previous);
            if (!restored) throw new Win32Exception();
        }
    }
}
