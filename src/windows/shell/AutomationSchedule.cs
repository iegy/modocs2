using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

// R13 Mo Automation, unattended runs. Both are opt-in per recipe and asked
// for explicitly: a Windows scheduled task (schtasks, the current user's
// account, no elevation) that starts MoDocs with --run-recipe, and watching
// the source folder while MoDocs is open. Unattended runs take only files
// this recipe has not processed before, skip partial downloads and files
// still being written, and never use a destination inside the source or the
// other way round, so results are never picked up again.
internal sealed partial class Shell
{
    readonly Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>();
    readonly Dictionary<string, Timer> watchTimers = new Dictionary<string, Timer>();
    AutomationRun backgroundRun;
    Task backgroundTask = Task.FromResult(0);
    bool automationStopped;

    internal string LastAutomationResult { get; private set; }
    internal int WatchCount { get { return watchers.Count; } }

    static string TaskName(string id) { return "MoDocs Recipe " + id; }

    // Runs schtasks.exe without a window. Returns the exit code and output.
    static Tuple<int, string> Schtasks(string arguments) {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using (var process = Process.Start(info)) {
            var output = process.StandardOutput.ReadToEndAsync();
            string error = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(30000)) { try { process.Kill(); } catch (InvalidOperationException) { } return Tuple.Create(-1, "timeout"); }
            return Tuple.Create(process.ExitCode, output.Result + error);
        }
    }

    internal static bool HasScheduledTask(string id) {
        return Schtasks("/Query /TN \"" + TaskName(id) + "\"").Item1 == 0;
    }

    internal static string ScheduledCommand(string id) {
        var result = Schtasks("/Query /XML /TN \"" + TaskName(id) + "\"");
        return result.Item1 == 0 ? result.Item2 : null;
    }

    static string CreateTask(string id, Dictionary<string, object> schedule) {
        string exe = Application.ExecutablePath;
        if (exe.Contains("\"")) return "ScheduleFailed";
        string command = "\\\"" + exe + "\\\" --run-recipe " + id;
        if (command.Length > 261) return "SchedulePathTooLong";
        string every = (string)schedule["every"] == "week" ? "WEEKLY /D " + (string)schedule["day"] : "DAILY";
        var result = Schtasks("/Create /F /TN \"" + TaskName(id) + "\" /SC " + every + " /ST " + (string)schedule["time"] +
            " /TR \"" + command + "\"");
        return result.Item1 == 0 ? null : "ScheduleFailed";
    }

    static void DeleteTask(string id) {
        if (HasScheduledTask(id)) Schtasks("/Delete /F /TN \"" + TaskName(id) + "\"");
    }

    // Apply a saved recipe's schedule and watch settings, asking first for
    // anything newly turned on. Returns a message for the window, or null.
    internal async Task<string> ApplyAutomation(string id, Dictionary<string, object> recipe, Dictionary<string, object> before) {
        var schedule = recipe["schedule"] as Dictionary<string, object>;
        bool watch = (bool)recipe["watch"];
        bool wasScheduled = before != null && before["schedule"] is Dictionary<string, object>;
        bool wasWatched = before != null && (bool)before["watch"];
        bool newlyUnattended = (schedule != null && !wasScheduled) || (watch && !wasWatched);
        if (newlyUnattended) {
            var choice = WorkspacePrompt("AutomationConsent", L("Mo Automation"),
                L("Run this recipe automatically? It reads the source folder and writes copies to the destination; originals are never changed. Process the files already in the folder too, or only files added from now on?"),
                "Only new files", "Include existing files");
            if (choice == DialogResult.Cancel) return "AutomationDeclined";
            await BatchWorker.Call(new Dictionary<string, object> { { "cmd", "mark_seen" }, { "store", recipeStore }, { "id", id },
                { "root", recipe["source"] }, { "recursive", recipe["recursive"] }, { "include", recipe["include"] },
                { "exclude", recipe["exclude"] }, { "files", choice == DialogResult.Yes ? null : new string[0] }, { "replace", true } });
        }
        string failure = null;
        if (schedule != null) failure = await Task.Run(() => CreateTask(id, schedule));
        else if (wasScheduled || before == null) await Task.Run(() => DeleteTask(id));
        StopWatching(id);
        if (watch) Watch(id, recipe);
        journal.Write("automation applied " + id + " schedule=" + (schedule != null) + " watch=" + watch + (failure != null ? " " + failure : ""));
        return failure;
    }

    internal async Task RemoveAutomation(string id) {
        StopWatching(id);
        await Task.Run(() => DeleteTask(id));
    }

    // Start watching the recipes that ask for it. Called once the window is shown.
    internal async Task StartAutomation() {
        if (automationStopped) return;
        try {
            var reply = await BatchWorker.Call(new { cmd = "recipes", store = recipeStore });
            foreach (Dictionary<string, object> r in (IEnumerable)reply["recipes"])
                if (!r.ContainsKey("broken") && (bool)r["watch"]) Watch((string)r["id"], r);
        } catch (Exception ex) { journal.Write("automation start " + BatchDetail(ex)); }
    }

    void Watch(string id, Dictionary<string, object> recipe) {
        string source = (string)recipe["source"];
        if (automationStopped || !Directory.Exists(source)) { journal.Write("automation watch skipped " + id); return; }
        var watcher = new FileSystemWatcher(source) { IncludeSubdirectories = (bool)recipe["recursive"],
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size, InternalBufferSize = 64 * 1024 };
        var timer = new Timer { Interval = 2000 };
        timer.Tick += async delegate { timer.Stop(); await RunWatched(id, timer); };
        FileSystemEventHandler changed = (s, e) => {
            if (IsDisposed) return;
            try { BeginInvoke((Action)delegate { if (!automationStopped && watchTimers.ContainsKey(id)) { timer.Stop(); timer.Start(); } }); }
            catch (InvalidOperationException) { }
        };
        watcher.Created += changed;
        watcher.Changed += changed;
        watcher.Renamed += (s, e) => changed(s, e);
        watcher.Error += (s, e) => changed(s, null);
        watchers[id] = watcher;
        watchTimers[id] = timer;
        watcher.EnableRaisingEvents = true;
        journal.Write("automation watching " + id);
    }

    void StopWatching(string id) {
        FileSystemWatcher watcher;
        if (watchers.TryGetValue(id, out watcher)) { watcher.EnableRaisingEvents = false; watcher.Dispose(); watchers.Remove(id); }
        Timer timer;
        if (watchTimers.TryGetValue(id, out timer)) { timer.Stop(); timer.Dispose(); watchTimers.Remove(id); }
    }

    async Task RunWatched(string id, Timer timer) {
        if (automationStopped || !watchTimers.ContainsKey(id)) return;
        if (!backgroundTask.IsCompleted) { timer.Interval = 5000; timer.Start(); return; }
        var task = RunUnattended(id, "watch");
        backgroundTask = task;
        string outcome = await task;
        // Files still being written, or a busy worker, are tried again shortly.
        if ((outcome == "waiting" || outcome == "Busy") && !automationStopped && watchTimers.ContainsKey(id)) {
            timer.Interval = outcome == "Busy" ? 15000 : 4000;
            timer.Start();
        }
    }

    // One unattended run: the recipe's own folders, only files not processed
    // before. Returns done, nothing, waiting, cancelled or a failure code.
    internal async Task<string> RunUnattended(string id, string trigger) {
        string outcome;
        try {
            var reply = await BatchWorker.Call(new { cmd = "recipes", store = recipeStore });
            var recipe = ((IEnumerable)reply["recipes"]).Cast<Dictionary<string, object>>()
                .FirstOrDefault(r => (string)r["id"] == id && !r.ContainsKey("broken"));
            if (recipe == null) { journal.Write("automation " + trigger + " missing " + id); return LastAutomationResult = "NotFound"; }
            if (automationRuns > 0) return LastAutomationResult = "Busy";
            var status = await BatchWorker.Call(new { cmd = "status" });
            if ((string)status["state"] == "running" || (string)status["state"] == "paused") return LastAutomationResult = "Busy";
            var pending = await BatchWorker.Call(new Dictionary<string, object> { { "cmd", "pending" }, { "store", recipeStore }, { "id", id },
                { "root", recipe["source"] }, { "recursive", recipe["recursive"] }, { "include", recipe["include"] }, { "exclude", recipe["exclude"] } });
            var files = ((IEnumerable)pending["files"]).Cast<string>().ToList();
            if (files.Count == 0) return LastAutomationResult = Convert.ToInt32(pending["waiting"]) > 0 ? "waiting" : "nothing";
            backgroundRun = new AutomationRun();
            var result = await RunRecipe(recipe, (string)recipe["source"], (string)recipe["destination"], backgroundRun, files);
            backgroundRun = null;
            outcome = (string)result["state"] == "done" ? "done" : (string)result["state"] == "cancelled" ? "cancelled" :
                (string)result["error"] ?? "Failed";
            // Taken files are recorded even when one failed, so a damaged file
            // is reported once instead of on every change in the folder.
            if (outcome != "cancelled" && outcome != "Busy")
                await BatchWorker.Call(new Dictionary<string, object> { { "cmd", "mark_seen" }, { "store", recipeStore }, { "id", id },
                    { "root", recipe["source"] }, { "recursive", recipe["recursive"] }, { "files", files } });
            await BatchWorker.Call(new { cmd = "record_run", store = recipeStore, entry = new Dictionary<string, object> {
                { "name", recipe["name"] }, { "source", recipe["source"] }, { "destination", recipe["destination"] },
                { "steps", ((IEnumerable)recipe["steps"]).Cast<object>().Count() }, { "state", (string)result["state"] },
                { "done", result["done"] }, { "failed", result["failed"] }, { "trigger", trigger } } });
            if (outcome == "done" && Convert.ToInt32(result["failed"]) > 0) outcome = "done-with-failures";
            journal.Write("automation " + trigger + " " + id + " " + outcome + " " + result["done"] + "/" + result["failed"]);
        } catch (Exception ex) {
            backgroundRun = null;
            outcome = BatchDetail(ex);
            journal.Write("automation " + trigger + " " + id + " error " + outcome);
        }
        return LastAutomationResult = outcome;
    }

    // Shutdown: stop watching and cancel a background run, keeping finished copies.
    async Task StopAutomation() {
        automationStopped = true;
        foreach (string id in watchers.Keys.ToList()) StopWatching(id);
        var run = backgroundRun;
        if (run != null) {
            run.Cancelled = true;
            var current = run.Current;
            if (current != null) current.Cancel();
        }
        await backgroundTask;
    }
}
