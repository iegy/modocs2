using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;

internal static class OpeningProbe
{
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);

    static async Task SendFirstEdit(DocumentTab tab, string format)
    {
        var point = tab.Surface.PointToScreen(new Point(tab.Surface.Width / 2, tab.Surface.Height / 2));
        var hit = WindowFromPoint(point);
        Require(hit == tab.Child || Shell.IsChild(tab.Surface.Handle, hit), "Embedded editor pointer hit");
        Cursor.Position = point;
        mouse_event(2, 0, 0, 0, UIntPtr.Zero);
        mouse_event(4, 0, 0, 0, UIntPtr.Zero);
        await Until(() => NativeKeyboard.EditorFocused(tab), "Pointer focus in the " + format + " editor");
        if (format == "pptx") Key(0x4d, true); // Insert a slide.
        else {
            await NativeKeyboard.TypeText("x", format == "xlsx" ? 35 : 0);
            if (format == "xlsx") Key(0x0d); // Commit the first cell.
        }
    }

    static void Require(bool condition, string stage)
    {
        if (!condition) throw new InvalidOperationException(stage);
    }

    static async Task Until(Func<bool> condition, string stage)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.ElapsedMilliseconds < 10000)
            await Task.Delay(15);
        Require(condition(), stage);
    }

    static void Key(ushort key, bool control = false)
    {
        if (control)
            NativeKeyboard.Send(new NativeKeyboard.KeyStroke { VirtualKey = 0x11 },
                new NativeKeyboard.KeyStroke { VirtualKey = key },
                new NativeKeyboard.KeyStroke { VirtualKey = key, Flags = 2 },
                new NativeKeyboard.KeyStroke { VirtualKey = 0x11, Flags = 2 });
        else
            NativeKeyboard.Send(new NativeKeyboard.KeyStroke { VirtualKey = key },
                new NativeKeyboard.KeyStroke { VirtualKey = key, Flags = 2 });
    }

    static string StartupStages(DocumentTab tab, DateTime command)
    {
        uint pid;
        Require(GetWindowThreadProcessId(tab.Child, out pid) != 0, "Identify the embedded Office process");
        DateTime officeStart;
        using (var office = Process.GetProcessById((int)pid)) officeStart = office.StartTime.ToUniversalTime();
        string processMs = Math.Round((officeStart - command).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        string folder = Environment.GetEnvironmentVariable("MODOCS_GUI_DIAGNOSTICS");
        if (String.IsNullOrEmpty(folder)) return processMs + ",,";
        string trace = Path.Combine(folder, "engine.jsonl");
        if (!File.Exists(trace)) return processMs + ",,";
        var json = new JavaScriptSerializer();
        var connected = File.ReadLines(trace).Select(line => json.DeserializeObject(line))
            .Cast<System.Collections.Generic.Dictionary<string,object>>()
            .FirstOrDefault(item => (string)item["stage"] == "engine-connected");
        if (connected == null) return processMs + ",,";
        double timestamp = Convert.ToDouble(connected["time"], CultureInfo.InvariantCulture);
        var unoReady = new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc).AddSeconds(timestamp);
        return String.Format(CultureInfo.InvariantCulture, "{0},{1:0},{2:0}", processMs,
            (unoReady - command).TotalMilliseconds, (unoReady - officeStart).TotalMilliseconds);
    }

    static async Task Open(Shell shell, string fixture, string template, string format,
        string mode, string output, int ordinal, long shellReady)
    {
        string source = mode == "saved" ? fixture : null;
        var command = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        long attached = -1, focused = -1;
        using (var watch = new Timer { Interval = 15 }) {
            watch.Tick += delegate {
                var page = shell.Current;
                if (page == null || page.Child == IntPtr.Zero) return;
                if (attached < 0) attached = clock.ElapsedMilliseconds;
                if (focused < 0 && NativeKeyboard.EditorFocused(page)) focused = clock.ElapsedMilliseconds;
            };
            watch.Start();
            Require(await shell.OpenDocument(source, template), "Open " + format + " " + shell.LastError);
            var tab = shell.Current;
            long opened = clock.ElapsedMilliseconds;
            Require(tab != null && tab.Editor != null && Shell.IsChild(tab.Surface.Handle, tab.Child),
                "The document has an embedded Office window");
            if (attached < 0) attached = opened;
            await Until(() => NativeKeyboard.EditorFocused(tab), "Focus the embedded " + format + " editor");
            if (focused < 0) focused = clock.ElapsedMilliseconds;
            watch.Stop();
            if (mode == "seed") {
                Require(await shell.SaveDocument(tab, fixture), "Save the native blank fixture " + format);
                Require(await shell.CloseDocument(tab), "Close the seed document");
                return;
            }
            Require(!tab.Dirty && !tab.Busy, "The open document starts clean");
            long inputSent = clock.ElapsedMilliseconds;
            int attempts = 0;
            try {
                for (; attempts < 2 && !tab.Dirty;) {
                    attempts++;
                    await SendFirstEdit(tab, format);
                    var response = Stopwatch.StartNew();
                    while (!tab.Dirty && response.ElapsedMilliseconds < 1500) await Task.Delay(15);
                }
            } catch (InvalidOperationException error) {
                Console.Error.WriteLine("{0} {1} #{2}: {3}", format, mode, ordinal, error.Message);
            }
            long edited = tab.Dirty ? clock.ElapsedMilliseconds : -1;
            if (edited < 0) Console.Error.WriteLine("No edit received for {0} {1} #{2}", format, mode, ordinal);
            Require(tab.OpeningTimes != null, "Open stage timings");
            string stages = tab.OpeningTimes;
            if (stages.Split(',').Length == 7) stages += ",,,,";
            Require(stages.Split(',').Length == 11, "Open stage timing columns");
            string startupStages = ordinal == 0 ? StartupStages(tab, command) : ",,";
            File.AppendAllText(output, String.Format(CultureInfo.InvariantCulture,
                "{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11}{12}", format, mode, ordinal == 0 ? "first" : "next",
                opened, attached, focused, inputSent, edited, stages, attempts, shellReady, startupStages, Environment.NewLine));
            string copy = Path.Combine(Path.GetDirectoryName(output), "edited-" + mode + "-" + ordinal + "." + format);
            if (File.Exists(copy)) File.Delete(copy);
            Require(await shell.SaveDocument(tab, copy), "Save the edited probe " + format);
            Require(await shell.CloseDocument(tab), "Close the edited probe " + format);
            if (File.Exists(copy)) File.Delete(copy);
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        var startup = Stopwatch.StartNew();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        WorkspaceSettings.Write("Language", "ar");
        var shell = new Shell(uri => {}, args[4]);
        int exit = 0;
        shell.Shown += async delegate {
            long shellReady = startup.ElapsedMilliseconds;
            try {
                // Hosted CI cannot activate a window launched in the background.
                // Put the harness on top before timing the first command.
                shell.TopMost = true;
                shell.Activate();
                await Task.Delay(100);
                string template = args[0] == "docx" ? "blank" : args[0] == "xlsx" ? "sheet" : "presentation";
                string fixture = Path.Combine(args[2], "blank." + args[0]);
                var original = args[1] == "saved" ? File.ReadAllBytes(fixture) : null;
                int rounds = args[1] == "seed" ? 1 : 2;
                for (int ordinal = 0; ordinal < rounds; ordinal++)
                    await Open(shell, fixture, template, args[0], args[1], args[3], ordinal, shellReady);
                Require(original == null || original.SequenceEqual(File.ReadAllBytes(fixture)), "Original blank fixture bytes");
            } catch (Exception ex) {
                Console.Error.WriteLine(ex);
                exit = 1;
            } finally { shell.Close(); }
        };
        Application.Run(shell);
        return exit;
    }
}
