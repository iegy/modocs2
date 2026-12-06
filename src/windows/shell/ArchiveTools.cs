using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// R15 Mo Archive: the seventh dedicated editor, opened from Mo Toolbox. The
// batch worker does every archive operation through the bundled libarchive;
// this window lists entries, asks for names and folders, follows progress and
// opens one staged entry in a workspace tab.
internal sealed partial class Shell
{
    static readonly string[] ArchiveKinds = { "zip", "7z", "tar", "tar.gz", "gz" };
    static string archiveStage;

    string ArchiveMessage(string code) {
        switch (code) {
            case "ArchiveLibraryMissing": return L("The archive component is missing. Reinstall MoDocs.");
            case "NotFound": return L("The file was not found.");
            case "NotAnArchive": return L("This file is not an archive MoDocs can read.");
            case "Damaged": return L("The archive is damaged or incomplete.");
            case "PasswordNeeded": return L("This archive needs a password. Type it and try again.");
            case "WrongPassword": return L("The password is not correct.");
            case "EncryptionUnsupported": return L("MoDocs can protect only ZIP archives with a password, and cannot open encrypted RAR files.");
            case "TooManyEntries": return L("The archive has more than 100,000 entries.");
            case "TooExpanded": return L("Stopped: the archive expands far beyond its size, which is how archive bombs work.");
            case "TooLarge": return L("Stopped: the extracted files would be too large.");
            case "NoSpace": return L("There is not enough free disk space.");
            case "NoDestination": return L("Choose an existing folder.");
            case "NameTaken": return L("That name is already used in the archive.");
            case "BadName": return L("Use a name without \\ / : * ? \" < > | and without device names.");
            case "EntryMissing": return L("That entry is no longer in the archive.");
            case "UnsafeEntry": return L("That entry cannot be opened safely.");
            case "Unsupported": return L("This archive format can be read but not changed.");
            case "OneFileOnly": return L("A GZIP file holds exactly one file. Use ZIP, 7Z or TAR for more.");
            case "BadLevel": return L("Choose a compression level.");
            case "VerifyFailed": return L("The new archive did not read back correctly, so the original was kept.");
            case "FileError": return L("The file could not be read or written.");
            default: return BatchMessage(code);
        }
    }

    static string ArchiveKindOf(string path) {
        string name = Path.GetFileName(path).ToLowerInvariant();
        if (name.EndsWith(".tar.gz") || name.EndsWith(".tgz")) return "tar.gz";
        string ext = Path.GetExtension(name).TrimStart('.');
        return ArchiveKinds.Contains(ext) ? ext : "zip";
    }

    static string ArchiveStage {
        get {
            if (archiveStage == null) {
                archiveStage = Path.Combine(Path.GetTempPath(), "modocs-archive-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(archiveStage);
            }
            return archiveStage;
        }
    }

    internal static void CleanArchiveStage() {
        if (archiveStage == null) return;
        try { Directory.Delete(archiveStage, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static string ArchiveSize(object value) {
        if (value == null) return "";
        double size = Convert.ToDouble(value);
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return (unit == 0 ? size.ToString("0") : size.ToString("0.#")) + " " + units[unit];
    }

    // Runs one archive job in the worker and returns its full result.
    async Task<Dictionary<string, object>> ArchiveJob(Dictionary<string, object> request, Action<long, long> progress,
        Func<bool> stopped) {
        request["cmd"] = "archive";
        await BatchWorker.Call(request);
        Dictionary<string, object> reply;
        bool asked = false;
        while (true) {
            await Task.Delay(150);
            if (!asked && stopped()) { asked = true; try { await BatchWorker.Call(new { cmd = "cancel" }); } catch (IOException) { } }
            reply = await BatchWorker.Call(new { cmd = "status" });
            if ((string)reply["state"] != "running") break;
            if (progress != null && reply["total"] != null) progress(Convert.ToInt64(reply["done"]), Convert.ToInt64(reply["total"]));
        }
        string state = (string)reply["state"];
        if (state == "cancelled") throw new OperationCanceledException();
        if (state != "done") {
            var failure = new IOException((reply["error"] as string) ?? "FileError");
            failure.Data["detail"] = failure.Message;
            throw failure;
        }
        var reader = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        return (Dictionary<string, object>)reader.DeserializeObject(File.ReadAllText((string)reply["report"], System.Text.Encoding.UTF8));
    }

    // One line of text from the user; null when cancelled.
    internal string AskValue(Form owner, string formName, string title, string value) {
        using (var box = Dialog(title)) {
            box.Name = formName;
            box.Size = new Size(460, 170);
            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(10) };
            var name = new TextBox { Name = "archiveNewName", Text = value, Dock = DockStyle.Fill, AccessibleName = title };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
            var ok = new Button { Name = "ok", Text = L("OK"), AutoSize = true, DialogResult = DialogResult.OK };
            var cancel = new Button { Name = "cancel", Text = L("Cancel"), AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.AddRange(new Control[] { cancel, ok });
            panel.Controls.Add(name, 0, 0);
            panel.Controls.Add(buttons, 0, 1);
            box.Controls.Add(panel);
            box.AcceptButton = ok;
            box.CancelButton = cancel;
            Colorize(box);
            box.Shown += delegate { name.Focus(); name.SelectAll(); };
            return box.ShowDialog(owner) == DialogResult.OK ? name.Text.Trim() : null;
        }
    }

    // Modal like the other tools; the work inside runs asynchronously.
    internal Task OpenArchive(string initial = null) {
        if (!closing) ShowArchive(initial);
        return Task.FromResult(true);
    }

    void ShowArchive(string initial) {
        using (var box = Dialog(L("Mo Archive"))) {
            box.Name = "MoArchive";
            box.FormBorderStyle = FormBorderStyle.Sizable;
            box.MinimumSize = new Size(760, 520);
            box.Size = new Size(1000, 680);
            box.KeyPreview = true;
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(8) };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            root.Controls.Add(bar, 0, 0);
            Func<string, string, Button> command = (name, text) => {
                var button = new Button { Name = name, Text = text, AutoSize = true, AccessibleName = text };
                bar.Controls.Add(button);
                return button;
            };
            var open = command("archiveOpen", L("Open archive…"));
            var create = command("archiveNew", L("New archive…"));
            var addFiles = command("archiveAdd", L("Add files…"));
            var addFolder = command("archiveAddFolder", L("Add folder…"));
            var remove = command("archiveRemove", L("Remove"));
            var rename = command("archiveRename", L("Rename…"));
            var extract = command("archiveExtract", L("Extract selected…"));
            var extractAll = command("archiveExtractAll", L("Extract all…"));
            var openEntry = command("archiveOpenEntry", L("Open in MoDocs"));
            var check = command("archiveTest", L("Test archive"));

            var entries = new ListView { Name = "archiveEntries", Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
                HideSelection = false, AllowDrop = true, AccessibleName = L("Archive contents"), RightToLeftLayout = arabic };
            entries.Columns.Add(L("Name"), 420);
            entries.Columns.Add(L("File size"), 110, HorizontalAlignment.Right);
            entries.Columns.Add(L("Modified"), 160);
            entries.Columns.Add(L("Type"), 120);
            root.Controls.Add(entries, 0, 1);

            var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            var level = BatchChoice("archiveLevel", new[] { "6", "9", "1", "0" },
                new[] { L("Normal compression"), L("Maximum compression"), L("Fast compression"), L("No compression") }, L("Compression level"));
            var passwordLabel = new Label { Text = L("Password (ZIP only):"), AutoSize = true, Margin = new Padding(12, 8, 3, 3) };
            var password = new TextBox { Name = "archivePassword", Width = 180, UseSystemPasswordChar = true, AccessibleName = L("Password") };
            var progress = new ProgressBar { Name = "archiveProgress", Width = 180, Height = 18, Margin = new Padding(12, 8, 3, 3) };
            options.Controls.AddRange(new Control[] { level, passwordLabel, password, progress });
            root.Controls.Add(options, 0, 2);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            var stop = new Button { Name = "archiveStop", Text = L("Stop"), AutoSize = true, Enabled = false };
            var close = new Button { Name = "cancel", Text = L("Close"), AutoSize = true, DialogResult = DialogResult.Cancel };
            var status = new Label { Name = "archiveStatus", AutoSize = true, Margin = new Padding(12, 8, 3, 3),
                Text = L("Open an archive or make a new one. ZIP, 7Z, TAR and GZIP can be changed; RAR can be browsed and extracted.") };
            footer.Controls.AddRange(new Control[] { stop, close, status });
            root.Controls.Add(footer, 0, 3);
            box.Controls.Add(root);
            box.CancelButton = close;

            string current = null;
            Dictionary<string, object> listing = null;
            var listed = new List<Dictionary<string, object>>();
            bool busy = false, stopping = false;
            Action updateCommands = () => {
                bool open_ = current != null && !busy, writable = open_ && listing != null && (bool)listing["writable"];
                int selected = entries.SelectedIndices.Count;
                bool oneFile = selected == 1 && (string)listed[entries.SelectedIndices[0]]["kind"] == "file";
                open.Enabled = create.Enabled = !busy;
                addFiles.Enabled = addFolder.Enabled = writable;
                remove.Enabled = writable && selected > 0;
                rename.Enabled = writable && selected == 1;
                extract.Enabled = open_ && selected > 0;
                extractAll.Enabled = check.Enabled = open_;
                openEntry.Enabled = open_ && oneFile;
                level.Enabled = password.Enabled = !busy;
                stop.Enabled = busy;
            };
            Func<string> secret = () => password.Text.Length > 0 ? password.Text : null;
            Func<Func<Task>, Task> guarded = async action => {
                if (busy) return;
                busy = true; stopping = false;
                progress.Value = 0;
                updateCommands();
                box.UseWaitCursor = true;
                try { await action(); }
                catch (OperationCanceledException) { status.Text = L("Stopped. Nothing was changed."); }
                catch (Exception ex) {
                    bool known = ex is IOException || ex.Data.Contains("detail");
                    string code = known ? BatchDetail(ex) : null;
                    status.Text = known ? ArchiveMessage(code) : L("The archive could not be processed.") + " (" + ex.GetType().Name + ")";
                    if (code == "PasswordNeeded" || code == "WrongPassword") { password.Focus(); password.SelectAll(); }
                } finally {
                    busy = false;
                    box.UseWaitCursor = false;
                    progress.Value = 0;
                    updateCommands();
                }
            };
            Action<long, long> onProgress = (done, total) => {
                progress.Value = total > 0 ? (int)Math.Min(100, done * 100 / total) : 0;
            };
            Func<Task> reload = async () => {
                status.Text = L("Reading the archive…");
                listing = await ArchiveJob(new Dictionary<string, object> { { "op", "describe" }, { "path", current }, { "password", secret() } },
                    null, () => stopping);
                listed = ((IEnumerable)listing["entries"]).Cast<Dictionary<string, object>>()
                    .OrderBy(e => (string)e["name"], StringComparer.CurrentCultureIgnoreCase).ToList();
                entries.BeginUpdate();
                entries.Items.Clear();
                foreach (var entry in listed) {
                    string kind = (string)entry["kind"];
                    var when = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Convert.ToDouble(entry["mtime"])).ToLocalTime();
                    var item = new ListViewItem(new[] { ((string)entry["name"]).TrimEnd('/'),
                        kind == "file" ? ArchiveSize(entry["size"]) : "",
                        Convert.ToDouble(entry["mtime"]) > 0 ? when.ToString("g") : "",
                        kind == "dir" ? L("Folder") : kind == "link" ? L("Link (not extracted)") : kind == "other" ? L("Special (not extracted)") :
                            (bool)entry["encrypted"] ? L("File, protected") : L("File") });
                    if (!(bool)entry["safe"]) item.ForeColor = Color.Firebrick;
                    entries.Items.Add(item);
                }
                entries.EndUpdate();
                box.Text = L("Mo Archive") + " — " + Path.GetFileName(current);
                status.Text = String.Format(L("{0} entries · {1} · {2}"), listed.Count, ((string)listing["format"]).ToUpperInvariant(),
                    (bool)listing["writable"] ? L("can be changed") : L("read and extract only"));
                if ((bool)listing["encrypted"] && secret() == null) status.Text += " · " + L("protected with a password");
                if (listed.Any(e => !(bool)e["safe"])) status.Text += " · " + L("entries in red have unsafe names and are skipped");
            };
            Func<string, Task> openPath = async path => {
                await guarded(async () => {
                    current = Path.GetFullPath(path);
                    listing = null;
                    try { await reload(); }
                    catch { current = null; listed.Clear(); entries.Items.Clear(); box.Text = L("Mo Archive"); throw; }
                });
            };
            Func<IList<string>, Task> addPaths = async paths => {
                if (paths.Count == 0) return;
                await guarded(async () => {
                    status.Text = L("Adding…");
                    var items = paths.Select(p => (object)new Dictionary<string, object> { { "source", p } }).ToList();
                    await ArchiveJob(new Dictionary<string, object> { { "op", "update" }, { "path", current },
                        { "changes", new Dictionary<string, object> { { "add", items } } },
                        { "level", int.Parse(BatchKey(level)) }, { "password", secret() } }, onProgress, () => stopping);
                    await reload();
                    status.Text = String.Format(L("Added {0} items."), paths.Count) + " " + status.Text;
                });
            };
            Func<string[]> selectedNames = () => entries.SelectedIndices.Cast<int>().Select(i => (string)listed[i]["name"]).ToArray();

            open.Click += async delegate {
                using (var pick = new OpenFileDialog { Title = L("Open archive…"),
                    Filter = L("Archives") + "|*.zip;*.7z;*.rar;*.tar;*.gz;*.tgz|" + L("All files") + "|*.*" }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    password.Text = "";
                    await openPath(pick.FileName);
                }
            };
            create.Click += async delegate {
                string[] sources;
                using (var pick = new OpenFileDialog { Title = L("Choose files for the new archive"), Multiselect = true, Filter = L("All files") + "|*.*" }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    sources = pick.FileNames;
                }
                string target;
                using (var save = new SaveFileDialog { Title = L("New archive…"), OverwritePrompt = true, AddExtension = true,
                    Filter = "ZIP (*.zip)|*.zip|7Z (*.7z)|*.7z|TAR (*.tar)|*.tar|TAR.GZ (*.tar.gz)|*.tar.gz|GZIP (*.gz)|*.gz",
                    FileName = Path.GetFileNameWithoutExtension(sources[0]) }) {
                    if (save.ShowDialog(box) != DialogResult.OK) return;
                    target = Path.GetFullPath(save.FileName);
                    string kind = ArchiveKinds[save.FilterIndex - 1];
                    string expected = kind == "tar.gz" ? ".tar.gz" : "." + kind;
                    if (!target.ToLowerInvariant().EndsWith(expected)) target += expected;
                }
                string chosen = ArchiveKindOf(target);
                if (secret() != null && chosen != "zip") { status.Text = ArchiveMessage("EncryptionUnsupported"); return; }
                await guarded(async () => {
                    status.Text = L("Making the archive…");
                    await ArchiveJob(new Dictionary<string, object> { { "op", "create" }, { "target", target },
                        { "items", sources.Select(p => (object)new Dictionary<string, object> { { "source", p } }).ToList() },
                        { "kind", chosen }, { "level", int.Parse(BatchKey(level)) }, { "password", secret() }, { "replace", File.Exists(target) } },
                        onProgress, () => stopping);
                    current = target;
                    await reload();
                    status.Text = String.Format(L("Made {0}."), Path.GetFileName(target)) + " " + status.Text;
                });
            };
            addFiles.Click += async delegate {
                using (var pick = new OpenFileDialog { Title = L("Add files…"), Multiselect = true, Filter = L("All files") + "|*.*" }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    await addPaths(pick.FileNames);
                }
            };
            addFolder.Click += async delegate {
                using (var pick = new FolderBrowserDialog { Description = L("Add folder…"), ShowNewFolderButton = false }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    await addPaths(new[] { pick.SelectedPath });
                }
            };
            remove.Click += async delegate {
                var names = selectedNames();
                if (names.Length == 0) return;
                if (WorkspacePrompt("archiveRemoveConfirm", L("Mo Archive"), "Remove the selected entries from the archive?", "Remove", null) != DialogResult.Yes)
                    return;
                await guarded(async () => {
                    status.Text = L("Removing…");
                    await ArchiveJob(new Dictionary<string, object> { { "op", "update" }, { "path", current },
                        { "changes", new Dictionary<string, object> { { "remove", names } } },
                        { "level", int.Parse(BatchKey(level)) }, { "password", secret() } }, onProgress, () => stopping);
                    await reload();
                    status.Text = String.Format(L("Removed {0} entries."), names.Length) + " " + status.Text;
                });
            };
            rename.Click += async delegate {
                var names = selectedNames();
                if (names.Length != 1) return;
                string old = names[0].TrimEnd('/');
                string leaf = old.Contains('/') ? old.Substring(old.LastIndexOf('/') + 1) : old;
                string typed = AskValue(box, "archiveName", L("Rename…"), leaf);
                if (String.IsNullOrEmpty(typed) || typed == leaf) return;
                if (typed.IndexOfAny(new[] { '/', '\\' }) >= 0) { status.Text = ArchiveMessage("BadName"); return; }
                string renamed = old.Contains('/') ? old.Substring(0, old.LastIndexOf('/') + 1) + typed : typed;
                await guarded(async () => {
                    status.Text = L("Renaming…");
                    await ArchiveJob(new Dictionary<string, object> { { "op", "update" }, { "path", current },
                        { "changes", new Dictionary<string, object> { { "rename", new Dictionary<string, object> { { old, renamed } } } } },
                        { "level", int.Parse(BatchKey(level)) }, { "password", secret() } }, onProgress, () => stopping);
                    await reload();
                });
            };
            Func<string[], Task> extractTo = async names => {
                string folder;
                using (var pick = new FolderBrowserDialog { Description = L("Extract to this folder"), ShowNewFolderButton = true,
                    SelectedPath = Path.GetDirectoryName(current) }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    folder = pick.SelectedPath;
                }
                await guarded(async () => {
                    status.Text = L("Extracting…");
                    var result = await ArchiveJob(new Dictionary<string, object> { { "op", "extract" }, { "path", current },
                        { "destination", folder }, { "names", names }, { "password", secret() } }, onProgress, () => stopping);
                    var skipped = ((IEnumerable)result["skipped"]).Cast<Dictionary<string, object>>().ToList();
                    status.Text = String.Format(L("Extracted {0} files to {1}."), result["done"], Path.GetFileName((string)result["folder"]));
                    if (skipped.Count > 0)
                        status.Text += " " + String.Format(L("{0} entries were skipped: links, unsafe names or duplicate names."), skipped.Count);
                });
            };
            extract.Click += async delegate { await extractTo(selectedNames()); };
            extractAll.Click += async delegate { await extractTo(null); };
            openEntry.Click += async delegate {
                var names = selectedNames();
                if (names.Length != 1) return;
                string ext = Path.GetExtension(names[0]).ToLowerInvariant();
                if (!WriterFormat(ext) && !CalcFormat(ext) && !PresentationFormat(ext) &&
                    !TextFiles.IsText(ext) && !new[] { ".pdf", ".png", ".jpg", ".jpeg", ".csv", ".tsv" }.Contains(ext)) {
                    status.Text = L("MoDocs cannot open this kind of file. Extract it instead.");
                    return;
                }
                string staged = null;
                await guarded(async () => {
                    status.Text = L("Opening…");
                    var result = await ArchiveJob(new Dictionary<string, object> { { "op", "stage" }, { "path", current },
                        { "name", names[0] }, { "folder", ArchiveStage }, { "password", secret() } }, null, () => stopping);
                    staged = (string)result["staged"];
                });
                if (staged == null) return;
                if (await OpenDocument(staged, "blank", true))
                    status.Text = String.Format(L("Opened {0} for viewing. Extract it to keep changes."), Path.GetFileName(staged));
                else status.Text = message.Text;
            };
            check.Click += async delegate {
                await guarded(async () => {
                    status.Text = L("Testing every entry…");
                    var result = await ArchiveJob(new Dictionary<string, object> { { "op", "test" }, { "path", current }, { "password", secret() } },
                        onProgress, () => stopping);
                    status.Text = String.Format(L("The archive is intact: {0} files, {1} checked."), result["files"], ArchiveSize(result["bytes"]));
                });
            };
            stop.Click += delegate { stopping = true; status.Text = L("Stopping…"); };
            entries.SelectedIndexChanged += delegate { updateCommands(); };
            entries.DoubleClick += delegate { if (openEntry.Enabled) openEntry.PerformClick(); };
            entries.DragEnter += (s, e) => { e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) && !busy ? DragDropEffects.Copy : DragDropEffects.None; };
            entries.DragDrop += async (s, e) => {
                var dropped = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (dropped == null || dropped.Length == 0) return;
                if (current != null && listing != null && (bool)listing["writable"]) await addPaths(dropped);
                else if (dropped.Length == 1 && File.Exists(dropped[0])) await openPath(dropped[0]);
            };
            box.KeyDown += (s, e) => {
                if (busy || !entries.Focused) return;
                if (e.KeyCode == Keys.Delete && remove.Enabled) { remove.PerformClick(); e.Handled = true; }
                else if (e.KeyCode == Keys.F2 && rename.Enabled) { rename.PerformClick(); e.Handled = true; }
                else if (e.KeyCode == Keys.Enter && openEntry.Enabled) { openEntry.PerformClick(); e.Handled = true; }
            };
            box.FormClosing += (s, e) => {
                if (busy) { e.Cancel = true; status.Text = L("Stop the current task first."); }
            };
            box.Shown += async delegate { if (initial != null) await openPath(initial); };
            updateCommands();
            Colorize(box);
            box.ShowDialog(this);
        }
    }
}
