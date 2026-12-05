using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// A single interactive controller owns its own profile, UNO pipe and Windows job.
// The R04 export queue has a separate worker and can be stopped independently.
internal sealed class EditorBridge : IDisposable
{
    readonly string root = AppDomain.CurrentDomain.BaseDirectory;
    readonly SemaphoreSlim serial = new SemaphoreSlim(1, 1);
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    Process process;
    internal long IntegrityMilliseconds { get; private set; }
    internal long LaunchMilliseconds { get; private set; }
    readonly string controller;
    internal string OfficeLocale { get; private set; }
    public EditorBridge(string script, string officeLocale = null) { controller = script; OfficeLocale = officeLocale; }
    string session;
    internal string Session { get { return session; } }
    readonly object replies = new object();
    TaskCompletionSource<Dictionary<string, object>> waiting;
    bool disconnected, aborted;
    internal static string PrivateFolder(string prefix) {
        string path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        using (var identity = WindowsIdentity.GetCurrent()) {
            security.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        Directory.CreateDirectory(path, security);
        return path;
    }

    internal void CancelLoading() {
        lock (replies) {
            aborted = true;
            if (process != null && !process.HasExited) {
                try { process.Kill(); }
                catch (InvalidOperationException) { if (!process.HasExited) throw; }
            }
        }
    }
    public event Action<string, int> Shortcut;
    public event Action Lost;
    public bool IsDisconnected { get { lock (replies) return disconnected; } }

    static readonly Lazy<bool> integrity = new Lazy<bool>(VerifyControllers);
    internal static void CheckIntegrity() { if (!integrity.Value) throw new IOException("ControllerIntegrity"); }
    static bool VerifyControllers() {
        string root = AppDomain.CurrentDomain.BaseDirectory;
        foreach (string line in File.ReadLines(Path.Combine(root, "controller.sha256"))) {
            string file = Path.Combine(root, "controller", line.Substring(66));
            using (var input = File.OpenRead(file))
            using (var hash = System.Security.Cryptography.SHA256.Create())
                if (!String.Equals(BitConverter.ToString(hash.ComputeHash(input)).Replace("-", ""), line.Substring(0, 64), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("ControllerIntegrity");
        }
        return true;
    }

    void Start()
    {
        var timing = Stopwatch.StartNew();
        CheckIntegrity();
        IntegrityMilliseconds = timing.ElapsedMilliseconds;
        timing.Restart();
        string program = Path.Combine(root, "runtime", "program");
        string[] homes = Directory.GetDirectories(program, "python-core-*");
        if (homes.Length != 1) throw new IOException("Runtime");
        session = PrivateFolder("modocs-edit-");
        var start = new ProcessStartInfo(Path.Combine(homes[0], "bin", "python.exe"));
        start.Arguments = "-B -s \"" + Path.Combine(root, "controller", controller + "c") +
            "\" \"" + program + "\" \"" + session + "\"";
        start.WorkingDirectory = program;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        start.EnvironmentVariables["PATH"] = program + ";" + start.EnvironmentVariables["PATH"];
        start.EnvironmentVariables["PYTHONHOME"] = homes[0];
        start.EnvironmentVariables["PYTHONPATH"] = program;
        start.EnvironmentVariables["UNO_PATH"] = program;
        start.EnvironmentVariables["URE_BOOTSTRAP"] = "vnd.sun.star.pathname:" + Path.Combine(program, "fundamental.ini");
        start.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        lock (replies) {
            if (aborted) throw new OperationCanceledException();
            process = Process.Start(start);
            LaunchMilliseconds = timing.ElapsedMilliseconds;
        }
    }

    async Task ReadReplies()
    {
        try
        {
            while (true)
            {
                string line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line == null) break;
                var reply = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(line);
                if (reply.ContainsKey("event"))
                {
                    if (Shortcut != null) Shortcut((string)reply["event"], Convert.ToInt32(reply["tab"]));
                }
                else
                {
                    lock (replies)
                        if (waiting != null) waiting.TrySetResult(reply);
                }
            }
        }
        catch (IOException) { /* Report the closed pipe to every outstanding caller below. */ }
        finally
        {
            lock (replies)
            {
                disconnected = true;
                if (waiting != null) waiting.TrySetException(new IOException("EditorExit"));
            }
            if (Lost != null) Lost();
        }
    }

    public async Task<Dictionary<string, object>> Call(object request)
    {
        if (!await serial.WaitAsync(TimeSpan.FromSeconds(65)).ConfigureAwait(false)) throw new IOException("EditorQueueTimeout");
        try
        {
            if (process == null)
            {
                await Task.Run((Action)Start).ConfigureAwait(false);
                reader = ReadReplies();
            }
            lock (replies)
            {
                if (disconnected) throw new IOException("EditorExit");
                waiting = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            string payload = json.Serialize(request);
            var wire = new StringBuilder();
            foreach (char c in payload)
                if (c > 127) wire.Append("\\u" + ((int)c).ToString("x4"));
                else wire.Append(c);
            var response = SendAndReceive(wire.ToString(), waiting.Task);
            using (var deadline = new CancellationTokenSource()) {
                var timeout = Task.Delay(TimeSpan.FromSeconds(60), deadline.Token);
                if (await Task.WhenAny(response, timeout).ConfigureAwait(false) != response) {
                    lock (replies) disconnected = true;
                    CancelLoading();
                    ObserveFailure(response);
                    throw new IOException("EngineTimeout");
                }
                deadline.Cancel();
            }
            var result = await response.ConfigureAwait(false);
            if (!(bool)result["ok"]) {
                var failure = new IOException((string)result["error"]);
                object detail;
                if (result.TryGetValue("detail", out detail) && detail is string && ((string)detail).Length > 0) failure.Data["detail"] = detail;
                throw failure;
            }
            return result;
        }
        finally { lock (replies) waiting = null; serial.Release(); }
    }

    async Task<Dictionary<string, object>> SendAndReceive(string line, Task<Dictionary<string, object>> response) {
        await process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
        return await response.ConfigureAwait(false);
    }

    static void ObserveFailure(Task response) {
        response.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }

    Task reader;

    public void Dispose()
    {
        if (process != null)
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(3000)) process.Kill();
            }
            process.WaitForExit();
            if (reader != null) reader.GetAwaiter().GetResult();
            process.Dispose();
        }
        if (session == null) return;
        for (int i = 0; i < 20 && Directory.Exists(session); i++)
            try { Directory.Delete(session, true); }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
    }
}
