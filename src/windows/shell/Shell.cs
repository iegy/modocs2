using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MoDocs.GuiSmoke")]

internal sealed class DocumentTab : Panel
{
    // Completes when a running recovery checkpoint releases the tab, so user
    // commands wait for it instead of being ignored as busy.
    internal Task Checkpoint = Task.FromResult(true);
    public readonly Panel Surface = new Panel { Dock = DockStyle.Fill };
    public int Id;
    public string Extension, Title, FilePath;
    internal string OpeningTimes;
    public IntPtr Child;
    internal int RecoveryGeneration = -1;
    internal readonly string RecoveryId = Guid.NewGuid().ToString("N");
    public EditorBridge Editor;
    internal EditorBridge SharedHost;
    internal System.Threading.CancellationTokenSource PrintCancel;
    internal Task PrintFinished;
    internal System.Diagnostics.Process PrintProcess;
    public PdfViewer PdfView;
    public ImageViewer ImageView;
    public TextView TextView;
    public bool ReadOnly, Dirty, Opening, CancelOpen, HasSaveTarget, TrackingChanges;
    TaskCompletionSource<bool> operation;
    public Task WhenIdle { get { return operation == null ? Task.FromResult(true) : operation.Task; } }
    public bool Busy
    {
        get { return operation != null; }
        set
        {
            if (value && operation == null)
                operation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            else if (!value && operation != null) {
                var done = operation;
                operation = null;
                done.TrySetResult(true);
            }
        }
    }
    public DocumentTab() { Controls.Add(Surface); }
}

internal sealed partial class Shell : Form
{
    [DllImport("user32.dll")] internal static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    readonly DocumentHost tabs = new DocumentHost();
    readonly ToolStrip tools = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(8, 4, 8, 4) };
    readonly WorkspaceFooter status;
    readonly ToolStripStatusLabel message = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    EditorBridge idleEditor, sharedOffice;
    Task<Dictionary<string, object>> sharedStartup;
    readonly bool lowMemory;
    string memoryPreference;
    DateTime lastOfficeClose;
    readonly Timer trimTimer = new Timer { Interval = 5000 };

    internal bool OfficePoolEmpty { get { return sharedOffice == null && idleEditor == null; } }
    internal bool LowMemory { get { return lowMemory; } }
    internal static bool UseLowMemory(string preference, ulong totalBytes) {
        return preference == "low" || (preference != "standard" && totalBytes > 0 && totalBytes <= (4UL << 30));
    }
    async Task TrimIdle(bool force) {
        var memory = OperationJournal.ReadMemory();
        if (!force && (DateTime.UtcNow - lastOfficeClose).TotalSeconds < 30 && (memory == null || memory.Available >= (384UL << 20))) return;
        var spare = idleEditor;
        idleEditor = null;
        EditorBridge host = null;
        if (sharedOffice != null && !tabs.Pages.Any(t => t.SharedHost == sharedOffice)) {
            host = sharedOffice; sharedOffice = null; sharedStartup = null;
        }
        if (spare != null || host != null) {
            journal.Write("office idle-release");
            await Task.Run(delegate { if (spare != null) spare.Dispose(); if (host != null) host.Dispose(); });
        }
    }

    void RetireSharedOffice(EditorBridge host) {
        if (host != sharedOffice) return;
        sharedOffice = null; sharedStartup = null;
        foreach (var page in tabs.Pages.Where(t => t.SharedHost == host))
            if (page.Editor != null) page.Editor.CancelLoading();
        var spare = idleEditor; idleEditor = null;
        Task.Run(delegate { if (spare != null) spare.Dispose(); host.Dispose(); });
        journal.Write("office shared-service-lost");
    }

    async Task<string> LeaseSharedOffice(DocumentTab tab) {
        if (sharedOffice != null && sharedOffice.IsDisconnected) RetireSharedOffice(sharedOffice);
        if (sharedOffice != null && sharedOffice.OfficeLocale != OfficeLocale && !tabs.Pages.Any(t => t.SharedHost == sharedOffice))
            await TrimIdle(true);
        if (sharedOffice == null) {
            sharedOffice = new EditorBridge("shared_office.py",OfficeLocale);
            var host = sharedOffice;
            host.Lost += delegate {
                if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)delegate { RetireSharedOffice(host); });
            };
            sharedStartup = sharedOffice.Call(new { cmd = "shared_start", ui_language = sharedOffice.OfficeLocale });
            journal.Write("office shared-start");
        }
        tab.SharedHost = sharedOffice;
        var result = await sharedStartup;
        return (string)result["pipe"];
    }
    readonly EditorBridge exports = new EditorBridge("export_service.py");
    TaskCompletionSource<string> exportResult;
    readonly ToolStripStatusLabel exportStatus = new ToolStripStatusLabel();
    readonly Dictionary<string, ToolStripButton> buttons = new Dictionary<string, ToolStripButton>();
    bool arabic = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar";
    readonly OperationJournal journal;
    internal string DiagnosticReport { get { return journal.Report(); } }
    bool closing, finished;
    int sequence;
    internal DocumentTab Current { get { return tabs.Selected; } }
    internal string LastError { get; private set; }

    readonly Action<Uri> launchPublisher;
    public Shell() : this(WorkspaceFooter.OpenInBrowser) { }
    internal Shell(Action<Uri> launcher, string memoryPolicy = null)
    {
        launchPublisher = launcher;
        journal = new OperationJournal(this);
        memoryPreference = memoryPolicy ?? WorkspaceSettings.Read("MemoryMode", "auto");
        var ram = OperationJournal.ReadMemory();
        lowMemory = UseLowMemory(memoryPreference, ram == null ? 0 : ram.Total);
        if (lowMemory) {
            trimTimer.Tick += async delegate { if (!closing && (idleEditor != null || sharedOffice != null)) await TrimIdle(false); };
            trimTimer.Start();
        }
        journal.Write(lowMemory ? "memory-mode low" : "memory-mode standard");
        SuspendLayout();
        Text = "MoDocs";
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(640, 420);
        Size = new Size(1040, 720);
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;
        Icon = Icon.ExtractAssociatedIcon(typeof(Shell).Assembly.Location);
        foreach (string id in new[] { "new", "open", "save", "saveAs", "copy", "writerSearch", "writerTrack", "print", "preview", "export", "convert", "language" })
        {
            string action = id;
            var button = new ToolStripButton { Name=id, DisplayStyle = ToolStripItemDisplayStyle.Text, Margin = new Padding(4, 1, 4, 1) };
            button.Click += async delegate { await Command(action); };
            buttons.Add(id, button);
            tools.Items.Add(button);
        }
        buttons["language"].Alignment = ToolStripItemAlignment.Right;
        exports.Shortcut += (state, unused) => {
            if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)delegate {
                if (exportResult != null) exportResult.TrySetResult(state);
            });
        };
        exports.Lost += delegate {
            if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)delegate {
                if (exportResult != null) exportResult.TrySetResult("failed");
            });
        };
        status = CreateFooter();
        status.Items.Insert(0, message);
        status.Items.Insert(1, exportStatus);
        InitWorkspace();
        InstallWorkspaceLayout();
        tabs.SelectionChanged += async delegate { RefreshUI(); await FocusTab(Current); };
        foreach (Control target in new Control[] { this, home, tabs, tools, header })
        {
            target.AllowDrop = true;
            target.DragEnter += delegate(object sender, DragEventArgs e) {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            target.DragDrop += async delegate(object sender, DragEventArgs e) {
                var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null) foreach (string path in paths) await OpenDocument(path);
            };
        }
        recoveryTimer.Tick += async delegate { await CheckpointEdits(); };
        recoveryTimer.Start();
        FormClosing += OnClosing;
        RefreshUI();
        ResumeLayout(true);
    }

    string OfficeLocale { get { return arabic ? "ar" : "en-US"; } }

    async Task<EditorBridge> AcquireEditor(string locale) {
        var bridge = idleEditor;
        idleEditor = null;
        if (bridge != null && !bridge.IsDisconnected && bridge.OfficeLocale == locale) return bridge;
        if (bridge != null) await Task.Run((Action)bridge.Dispose);
        bridge = new EditorBridge("editor.py",locale);
        bridge.Lost += delegate {
            if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)delegate {
                if (closing || !tabs.Pages.Any(t => t.Editor == bridge)) return;
                RefreshUI();
                message.Text = L("Editor stopped. Other tabs remain available.");
            });
        };
        bridge.Shortcut += (action, id) => {
            if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)(async delegate {
                DocumentTab page = tabs.Pages.FirstOrDefault(item => item.Id == id);
                if (page == null) return;
                if (action == "changed" || action == "clean")
                {
                    page.Dirty = action == "changed";
                    RefreshUI();
                }
                else if (Current == page) await Command(action);
            }));
        };
        return bridge;
    }

    async Task ReleaseEditor(DocumentTab tab, bool reusable) {
        var bridge = tab.Editor;
        var host = tab.SharedHost;
        tab.SharedHost = null;
        tab.Editor = null;
        lastOfficeClose = DateTime.UtcNow;
        if (bridge != null) {
            // An open low-memory tab already keeps the shared engine warm. Retaining a
            // second, idle Python controller adds private memory until the next open.
            bool sharedEngineInUse = host != null && tabs.Pages.Any(t => t.SharedHost == host);
            if (reusable && !closing && idleEditor == null && !bridge.IsDisconnected && !sharedEngineInUse) idleEditor = bridge;
            else await Task.Run((Action)bridge.Dispose);
        }
        if (!reusable && host != null && host == sharedOffice) {
            if (!tabs.Pages.Any(t => t.SharedHost == host)) await TrimIdle(true);
            else {
                try {
                    await host.Call(new { cmd = "release_frame", tab = tab.Id });
                    return;
                } catch (Exception ex) { RecordError(ex); }
                try { await host.Call(new { cmd = "shared_health" }); }
                catch (IOException) { RetireSharedOffice(host); }
            }
        }
    }

    string L(string english) { return WorkspaceText.Get(english,arabic); }
    void RefreshUI()
    {
        tools.RightToLeft = arabic ? RightToLeft.Yes : RightToLeft.No;
        message.TextAlign = arabic ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft;
        buttons["new"].Enabled = true;
        buttons["open"].Enabled = true;
        buttons["new"].Text = L("New");
        buttons["open"].Text = L("Open…");
        buttons["save"].Text = L("Save");
        buttons["saveAs"].Text = L("Save as…");
        buttons["writerSearch"].Text = L("Find and replace…");
        buttons["print"].Text = L("Print…");
        buttons["preview"].Text = L("Print preview…");
        buttons["copy"].Text = L("Save a copy…");
        buttons["export"].Text = CalcDocument(Current) ? L("Export spreadsheet…") : L("Export document to PDF…");
        buttons["convert"].Text = exportResult == null ? L("Convert external file…") : L("Cancel export");
        buttons["language"].Text = L("العربية");
        var tab = Current;
        buttons["save"].Enabled = tab != null && !tab.Busy && !tab.ReadOnly && tab.Editor != null && !tab.Editor.IsDisconnected;
        buttons["print"].Enabled = buttons["preview"].Enabled = tab != null && !tab.Busy && (tab.PdfView != null || (tab.Editor != null && !tab.Editor.IsDisconnected));
        if (tab != null && tab.PrintCancel != null) {
            buttons["print"].Text = L("Cancel print");
            buttons["print"].Enabled = true;
            buttons["preview"].Enabled = false;
        }
        if (tab != null && tab.ImageView != null) buttons["save"].Enabled = !tab.Busy;
        if (tab != null && tab.TextView != null) buttons["save"].Enabled = !tab.Busy && !tab.ReadOnly;
        if (tab != null && tab.PdfView != null) buttons["save"].Enabled = !tab.Busy;
        buttons["saveAs"].Enabled = buttons["copy"].Enabled = buttons["save"].Enabled;
        buttons["export"].Enabled = buttons["save"].Enabled && tab.Editor != null && !homeSelected;
        foreach (DocumentTab page in tabs.Pages)
            page.Text = (page.Dirty ? "* " : "") + page.Title + (page.ReadOnly && page.ImageView == null && page.PdfView == null ? L(" (view)") : "");
        Text = tab == null ? "MoDocs" : tab.Title + " — MoDocs";
        RefreshWorkspace();
        foreach (var button in buttons.Values) WorkspaceText.Describe(button);
        WorkspaceText.Describe(buttons["new"],L("Create a new document"),"Ctrl+N");
        WorkspaceText.Describe(buttons["open"],L("Open a local document"),"Ctrl+O");
        WorkspaceText.Describe(buttons["save"],L("Save the current document"),"Ctrl+S");
        WorkspaceText.Describe(buttons["writerSearch"],null,"Ctrl+H");
        WorkspaceText.Describe(buttons["writerTrack"],null,"Ctrl+Shift+E");
        WorkspaceText.Describe(buttons["preview"],L("Preview the current document before printing"));
        WorkspaceText.Describe(buttons["language"],L("Switch the interface language"));
        message.Text = tab != null && tab.Busy ? L("Working…") : "";
    }

    // viewOnly: a copy MoDocs made (an entry staged from an archive), shown
    // without saving so no one mistakes it for the original.
    internal Task<bool> OpenDocument(string path, string template = "blank", bool viewOnly = false) {
        return journal.Track("open", () => OpenDocumentCore(path, template, viewOnly));
    }

    async Task<bool> OpenDocumentCore(string path, string template, bool viewOnly = false)
    {
        if (closing) return false;
        if (tabs.Pages.Count >= 5) { message.Text = L("Close a tab to open another."); return false; }
        string ext = path == null ? NewDocumentExtension(template) : Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".dotx") ext = ".docx";
        else if (ext == ".ott") ext = ".odt";
        else if (ext == ".xltx" || ext == ".csv" || ext == ".tsv") ext = ".xlsx";
        else if (ext == ".ots") ext = ".ods";
        else if (ext == ".potx") ext = ".pptx";
        else if (ext == ".otp") ext = ".odp";
        if (!WriterFormat(ext) && !CalcFormat(ext) && !PresentationFormat(ext) && !TextFiles.IsText(ext) &&
            !new[] { ".pdf", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".ico" }.Contains(ext))
        { message.Text = L("Unsupported file type."); return false; }
        if (lowMemory) {
            var memory = OperationJournal.ReadMemory();
            if (memory != null && memory.Available < (192UL << 20)) {
                await TrimIdle(true);
                memory = OperationJournal.ReadMemory();
                if (memory != null && memory.Available < (192UL << 20)) {
                    journal.Write("open memory-pressure");
                    message.Text = L("Memory is low. Save and close a document or free memory before opening another.");
                    return false;
                }
            }
        }
        bool image = new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".ico" }.Contains(ext);

        var tab = new DocumentTab { Id = ++sequence, Busy = true, Opening = true, Extension = ext, FilePath = path,
            ReadOnly = viewOnly || new[] { ".pdf", ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico" }.Contains(ext),
            Title = path == null ? TemplateLabel(template) : Path.GetFileName(path) };
        homeSelected = false; homeDirty = true;
        tabs.Add(tab); // Selecting the new tab refreshes the workspace.
        var surface = tab.Surface;
        IntPtr parent = surface.Handle;
        surface.Resize += delegate { Fit(tab); };
        try
        {
            var loading = new Label { Text = L("Loading document…"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
            surface.Controls.Add(loading);
            if (ext == ".pdf") {
                tab.PdfView = new PdfViewer(path, arabic, tab, this, RefreshUI);
                Colorize(tab.PdfView);
                await tab.PdfView.Open();
                if (tab.CancelOpen) throw new OperationCanceledException();
                loading.Dispose();
                surface.Controls.Add(tab.PdfView);
                tab.Child = tab.PdfView.Handle;
                tab.Opening = false; tab.Busy = false; Remember(path); RefreshUI();
                return true;
            }
            if (TextFiles.IsText(ext)) {
                var content = path == null ? new TextContent { Text = "", EncodingKey = "utf-8", Newline = "\r\n" } :
                    await Task.Run(() => TextFiles.Load(path));
                if (tab.CancelOpen) throw new OperationCanceledException();
                loading.Dispose();
                tab.TextView = new TextView(content, ext, arabic, tab, this, RefreshUI);
                var opened = tab.TextView;
                opened.Quiet(delegate {
                    opened.Editor.ReadOnly = tab.ReadOnly;
                    opened.Mark("before colors");
                    Colorize(opened);
                    opened.Mark("colored");
                    surface.Controls.Add(opened);
                });
                tab.TextView.Mark("attached");
                tab.Child = tab.TextView.Handle;
                tab.Opening = false; tab.Busy = false;
                if (path != null) Remember(path);
                RefreshUI();
                tab.TextView.Ready();
                tab.TextView.Recolor();
                tab.TextView.Editor.Focus();
                return true;
            }
            if (image) {
                var bitmap = await Task.Run(() => ImageViewer.LoadBitmap(path, lowMemory, true));
                if (tab.CancelOpen) { bitmap.Dispose(); throw new OperationCanceledException(); }
                loading.Dispose();
                tab.ImageView = new ImageViewer(bitmap, arabic, tab, this, RefreshUI);
                Colorize(tab.ImageView);
                surface.Controls.Add(tab.ImageView);
                tab.Child = tab.ImageView.Handle;
                tab.Opening = false; tab.Busy = false;
                Remember(path);
                RefreshUI();
                return true;
            }
            var leaseTime = System.Diagnostics.Stopwatch.StartNew();
            string pipe = lowMemory ? await LeaseSharedOffice(tab) : null;
            leaseTime.Stop();
            if (tab.CancelOpen) throw new OperationCanceledException();
            tab.Editor = await AcquireEditor(lowMemory ? tab.SharedHost.OfficeLocale : OfficeLocale);
            if (tab.CancelOpen) throw new OperationCanceledException();
            var result = await tab.Editor.Call(new { cmd = "open", tab = tab.Id, path, template, arabic, ui_language = tab.Editor.OfficeLocale, shared_pipe = pipe, host = parent.ToInt64(),
                                                   width = Math.Max(1, surface.Width), height = Math.Max(1, surface.Height) });
            if (tab.CancelOpen) throw new OperationCanceledException();
            bool freshController = Convert.ToInt32(result["import_ms"]) > 0 || Convert.ToInt32(result["uno_connect_ms"]) > 0;
            loading.Dispose();
            tab.Child = new IntPtr(Convert.ToInt64(result["hwnd"]));
            tab.TrackingChanges = result.ContainsKey("tracking_changes") && (bool)result["tracking_changes"];
            if (!IsChild(parent, tab.Child)) throw new IOException("NativeParent");
            Fit(tab);
            tab.Opening = false;
            tab.Busy = false;
            RefreshUI();
            string stages = String.Format(CultureInfo.InvariantCulture,
                "{0},{1},{2},{3},{4},{5},{6},{7},{8},{9}",leaseTime.ElapsedMilliseconds,
                freshController ? tab.Editor.IntegrityMilliseconds : 0, freshController ? tab.Editor.LaunchMilliseconds : 0,
                result["import_ms"],result["uno_connect_ms"],result["snapshot_ms"],result["model_ms"],
                result["peer_ms"],result["load_ms"],result["prepare_ms"]);
            var activation = System.Diagnostics.Stopwatch.StartNew();
            await FocusTab(tab);
            tab.OpeningTimes = stages + "," + activation.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
            journal.Write("office lease,integrity,launch,imports,uno,snapshot,model,peer,load,prepare,activate-ms=" + tab.OpeningTimes);
            if (path != null) Remember(path);
            return true;
        }
        catch (Exception ex) { if (!tab.CancelOpen) Error(ex); }
        if (tab.PdfView != null) { await tab.PdfView.Stop(); tab.PdfView.Dispose(); }
        await ReleaseEditor(tab, false);
        RemoveTab(tab,false); ShowLastError(); return false;
    }

    static void Fit(DocumentTab tab)
    {
        if (tab.ImageView == null && tab.PdfView == null && tab.TextView == null && tab.Child != IntPtr.Zero)
            SetWindowPos(tab.Child, IntPtr.Zero, 0, 0, tab.Surface.ClientSize.Width,
                         tab.Surface.ClientSize.Height, 0x4000 | 0x0010 | 0x0004);
    }

    internal async Task FocusTab(DocumentTab tab)
    {
        if (tab != null && tab.TextView != null && !tab.Busy && Current == tab && !closing && !homeSelected) { tab.TextView.Editor.Focus(); return; }
        if (tab == null || tab.Editor == null || tab.ImageView != null || tab.PdfView != null || tab.Busy || tab.Child == IntPtr.Zero || Current != tab || closing || homeSelected) return;
        try { await tab.Editor.Call(new { cmd = "focus", tab = tab.Id }); }
        catch (Exception ex) { Error(ex); }
    }

    internal Task<bool> SaveDocument(DocumentTab tab, string destination, string mode = "save") {
        return journal.Track("save", () => SaveDocumentCore(tab, destination, mode));
    }

    async Task<bool> SaveDocumentCore(DocumentTab tab, string destination, string mode)
    {
        if (tab != null) await tab.Checkpoint;
        if (tab == null || tab.Busy || tab.ReadOnly) return false;
        tab.Busy = true;
        tab.Surface.Enabled = false;
        RefreshUI();
        try
        {
            if (tab.TextView != null) await tab.TextView.Save(destination, mode);
            else await tab.Editor.Call(new { cmd = mode, tab = tab.Id, path = destination });
            if (mode == "save_copy") return true;
            tab.HasSaveTarget = true;
            tab.Title = Path.GetFileName(destination);
            tab.FilePath = destination; Remember(destination);
            return true;
        }
        catch (Exception ex) { Error(ex); return false; }
        finally { tab.Surface.Enabled = true; tab.Busy = false; RefreshUI(); ShowLastError(); }
    }

    void Remember(string path)
    {
        if (WorkspaceSettings.Read("History", "on") == "on") WorkspaceSettings.Update("Recent", path, true);
        homeDirty = true;
    }

    string ChooseDestination(DocumentTab tab,bool copy=false)
    {
        using (var dialog = new SaveFileDialog {
            Title = L("Save a new copy"), Filter = "*" + tab.Extension + "|*" + tab.Extension +
                (copy && tab.Extension==".xls" ? "|Excel (*.xlsx)|*.xlsx" :
                 copy && tab.Extension==".ppt" ? "|PowerPoint (*.pptx)|*.pptx" : ""),
            DefaultExt = tab.Extension.Substring(1), FileName = Path.GetFileNameWithoutExtension(tab.Title) + L(" - copy") + tab.Extension })
        {
            dialog.FileOk += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                if (File.Exists(dialog.FileName)) {
                    e.Cancel = true;
                    WorkspacePrompt("ProtectedDestination","MoDocs","Choose an unused name to protect the existing file.");
                }
            };
            return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
        }
    }

    internal Task<bool> CloseDocument(DocumentTab tab) {
        return journal.Track("close", () => CloseDocumentCore(tab));
    }

    async Task<bool> CloseDocumentCore(DocumentTab tab)
    {
        if (tab != null && tab.PrintCancel != null) {
            tab.PrintCancel.Cancel();
            await tab.PrintFinished;
        }
        if (tab != null && tab.Opening) {
            tab.CancelOpen = true;
            if (tab.Editor != null) tab.Editor.CancelLoading();
            if (tab.PdfView != null) tab.PdfView.CancelLoading();
            await tab.WhenIdle;
            return tab.IsDisposed;
        }
        if (tab != null && tab.PdfView == null) await tab.Checkpoint;
        if (tab == null || tab.Busy) return false;
        if (tab.PdfView != null) {
            if (tab.PdfView.Dirty) {
                var choice = WorkspacePrompt("SavePdfBeforeClosing",tab.Title,"Save the edited PDF before closing?",
                    "Save PDF as…","Discard changes");
                if (choice != DialogResult.No && (choice != DialogResult.Yes || !await tab.PdfView.SavePdf("saveAs"))) return false;
            }
            tab.Busy = true; await tab.PdfView.Stop(); RemoveTab(tab); return true;
        }
        if (tab.TextView != null) {
            if (tab.TextView.Dirty && !tab.ReadOnly) {
                var choice = WorkspacePrompt("SaveCopyBeforeClosing",tab.Title,"Save the edited text before closing?",
                    tab.HasSaveTarget ? "Save" : "Save as…","Discard changes");
                if (choice == DialogResult.Cancel) return false;
                if (choice == DialogResult.Yes) {
                    string target = tab.HasSaveTarget ? tab.FilePath : ChooseDestination(tab);
                    if (target == null || !await SaveDocument(tab, target, tab.HasSaveTarget ? "update" : "save")) return false;
                }
            }
            ClearRecovery(tab); RemoveTab(tab); return true;
        }
        if (tab.ImageView != null) {
            if (tab.ImageView.Dirty) {
                var choice = WorkspacePrompt("SaveImageBeforeClosing",tab.Title,"Save the edited image before closing?",
                    "Save image as…","Discard changes");
                if (choice != DialogResult.No && (choice != DialogResult.Yes || !await tab.ImageView.SaveImage())) return false;
            }
            ClearRecovery(tab); RemoveTab(tab); return true;
        }
        if (tab.Editor.IsDisconnected) {
            var discard = WorkspacePrompt("EditorStopped",tab.Title,
                "The editor stopped. Close this tab? Unsaved edits may be lost.","Close tab");
            if (discard != DialogResult.Yes) return false;
            tab.Busy = true; await ReleaseEditor(tab, false);
            RemoveTab(tab);
            return true;
        }
        tab.Busy = true;
        tab.Surface.Enabled = false;
        RefreshUI();
        try
        {
            bool dirty = false;
            if (!tab.ReadOnly) {
                try { dirty = (bool)(await tab.Editor.Call(new { cmd = "dirty", tab = tab.Id }))["dirty"]; }
                catch (IOException ex) {
                    if (!ex.Message.Contains("DisposedException@")) throw;
                    var discard = WorkspacePrompt("EditorLostDocument",tab.Title,
                        "The editor lost this document. Close the tab and discard any unsaved changes?","Discard changes");
                    if (discard != DialogResult.Yes) return false;
                }
            }
            if (dirty)
            {
                var choice = WorkspacePrompt("SaveCopyBeforeClosing",tab.Title,"Save a copy before closing?",
                    "Save a copy…","Discard changes");
                if (choice != DialogResult.No && choice != DialogResult.Yes) return false;
                if (choice == DialogResult.Yes) {
                    string path = ChooseDestination(tab);
                    if (path == null) return false;
                    await tab.Editor.Call(new { cmd = "save", tab = tab.Id, path });
                }
            }
            bool force = false;
            try { await tab.Editor.Call(new { cmd = "close", tab = tab.Id }); }
            catch (IOException ex) {
                RecordError(ex);
                var choice = WorkspacePrompt("CloseEditor",tab.Title,
                    "The document's frame could not close. Stop its isolated editor? Changes since the last recovery copy may be lost.",
                    "Stop editor");
                if (choice != DialogResult.Yes) return false;
                force = true;
            }
            if (force) {
                tab.Editor.CancelLoading();
                await ReleaseEditor(tab, false);
                RemoveTab(tab);
                return true;
            }
            ClearRecovery(tab);
            await ReleaseEditor(tab, true);
            RemoveTab(tab);
            return true;
        }
        catch (Exception ex) { Error(ex); return false; }
        finally { if (!tab.IsDisposed) { tab.Busy = false; tab.Surface.Enabled = true; } RefreshUI(); ShowLastError(); }
    }

    void RemoveTab(DocumentTab tab,bool remember=true) {
        if(remember && !tab.Opening) RememberClosed(tab.FilePath);
        tab.Busy = false; tabs.Remove(tab); tab.Dispose(); RefreshUI();
    }
    void Error(Exception ex) { RecordError(ex); LastError = ex.Message; ShowLastError(); }
    void ShowLastError() {
        if (LastError == null) return;
        if (LastError.StartsWith("ActiveContentError@"))
            message.Text = L("This document contains encrypted or active content. Its original was preserved.");
        else if (LastError.StartsWith("UnsupportedWriterContentError@"))
            message.Text = L("Mo Writer cannot safely save some content in this format. Its original was preserved.");
        else if (LastError.StartsWith("ExternalLinkError@"))
            message.Text = L("External document links are blocked in offline mode.");
        else if (LastError.StartsWith("ConcurrentSaveError@"))
            message.Text = L("Another writer changed the destination. Its version is in the adjacent previous-version backup. Save As to continue.");
        else if (LastError.StartsWith("FileExistsError@"))
            message.Text = L("The destination exists or changed. Choose a new filename.");
        else if (LastError == "EngineTimeout")
            message.Text = L("This document's engine timed out. Check Home for a recovery copy.");
        else if (LastError == "PrintTimeout")
            message.Text = L("Printing timed out. Check the printer and try again.");
        else if (LastError == "PrinterUnavailable")
            message.Text = L("No printer is available. Check Windows printer settings.");
        else if (LastError == "TextTooLarge")
            message.Text = L("This text file is larger than 32 MB.");
        else if (LastError == "BinaryText" || LastError == "TextEncodingMismatch")
            message.Text = L("This file is not text MoDocs can read.");
        else if (LastError == "TextEncodingLoss")
            message.Text = L("Some characters cannot be stored in that encoding. Keep UTF-8 for this text.");
        else if (LastError == "DestinationChanged" || LastError == "UnsafeDestination")
            message.Text = L("The destination exists or changed. Choose a new filename.");
        else if (LastError == "ChangedRetained")
            message.Text = L("Another writer changed the destination. Its version is in the adjacent previous-version backup. Save As to continue.");
        else if (LastError == "MultiFrameImage")
            message.Text = L("This image has several pages or frames. MoDocs opens single-frame images only.");
        else if (LastError == "UnsupportedImage")
            message.Text = L("This image format is not supported. MoDocs opens JPEG, PNG, BMP, GIF, TIFF and ICO images.");
        else if (LastError == "ImageTooLarge")
            message.Text = L("The image is larger than 24 megapixels or 100 MB.");
        else if (LastError == "ImageMemoryPressure")
            message.Text = L("Close another document or free memory before opening this image.");
        else message.Text = L("Operation failed. Open About MoDocs to export diagnostics.");
    }

    internal Task<bool> ExportDocument(DocumentTab tab, string path) {
        string ext=Path.GetExtension(path).ToLowerInvariant();
        bool delimited=ext==".csv" || ext==".tsv";
        if(delimited && !CalcDocument(tab)) return Task.FromResult(false);
        return journal.Track(delimited ? "export-sheet" : "export-pdf", () => ExportDocumentCore(tab, path,delimited));
    }

    async Task<bool> ExportDocumentCore(DocumentTab tab, string path,bool delimited)
    {
        if (tab != null) await tab.Checkpoint;
        if (tab == null || tab.ReadOnly || tab.Busy || tab.Editor == null) return false;
        tab.Busy = true;
        tab.Surface.Enabled = false;
        RefreshUI();
        try {
            await tab.Editor.Call(new { cmd = delimited ? "export_delimited" : "export_pdf", tab = tab.Id, path });
            return true;
        }
        catch (Exception ex) { Error(ex); return false; }
        finally { tab.Surface.Enabled = true; tab.Busy = false; RefreshUI(); ShowLastError(); }
    }

    internal async Task<string> ExportFile(string source, string destination)
    {
        if (exportResult != null) return "busy";
        exportResult = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        RefreshUI();
        exportStatus.Text = L("Exporting…");
        try {
            await exports.Call(new { cmd = "export", source, destination });
            string state = await exportResult.Task;
            exportStatus.Text = state == "completed" ? L("PDF saved") :
                state == "cancelled" ? L("Export cancelled") : L("Export failed");
            return state;
        }
        catch (Exception ex) { Error(ex); exportStatus.Text = L("Export failed"); return "failed"; }
        finally { exportResult = null; RefreshUI(); }
    }

    async Task PickDocuments(string filter=null)
    {
        if (closing) return;
        using (var dialog = new OpenFileDialog { Title = L("Open…"), Multiselect = true, Filter = filter ??
            L("Supported files")+"|*.docx;*.odt;*.rtf;*.doc;*.dotx;*.ott;*.xlsx;*.xltx;*.xls;*.ods;*.ots;*.csv;*.tsv;*.pptx;*.odp;*.ppt;*.potx;*.otp;*.txt;*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.ico" })
            if (dialog.ShowDialog(this)==DialogResult.OK)
                foreach (string file in dialog.FileNames) await OpenDocument(file);
    }

    internal async Task Command(string action)
    {
        if (closing) return;
        LastError = null;
        var tab = Current;
        switch (action)
        {
            case "export":
                if (tab == null || homeSelected || tab.ReadOnly || tab.Busy) break;
                using (var dst = new SaveFileDialog { Title = buttons["export"].Text,
                    Filter = CalcDocument(tab) ? "PDF|*.pdf|CSV (UTF-8)|*.csv|TSV (UTF-8)|*.tsv" : "PDF|*.pdf",
                    DefaultExt = "pdf" }) {
                    if (dst.ShowDialog(this) != DialogResult.OK) break;
                    string ext=Path.GetExtension(dst.FileName).ToLowerInvariant();
                    if ((ext==".csv" || ext==".tsv") && WorkspacePrompt("ExportSheetValues",tab.Title,
                        "Export the current sheet’s displayed values? Save the workbook to keep formulas, formatting and other sheets.",
                        "Export values")!=DialogResult.Yes) break;
                    await ExportDocument(tab, dst.FileName);
                }
                break;
            case "print": case "preview": if (!homeSelected) await PrintTab(tab, action == "preview"); break;
            case "convert":
                if (exportResult != null) {
                    try { await exports.Call(new { cmd = "cancel" }); } catch (Exception ex) { Error(ex); }
                    break;
                }
                using (var src = new OpenFileDialog { Title = L("Choose a saved Office file"), Filter = L("Office documents")+"|*.docx;*.xlsx;*.pptx" })
                using (var dst = new SaveFileDialog { Title = L("Choose a new PDF file"), Filter = "PDF|*.pdf", DefaultExt = "pdf" })
                    if (src.ShowDialog(this) == DialogResult.OK && dst.ShowDialog(this) == DialogResult.OK)
                        await ExportFile(src.FileName, dst.FileName);
                break;
            case "new":
                using (var box = Dialog(L("Create a document"))) {
                    box.Name="NewDocument";
                    box.AutoSize=true;box.AutoSizeMode=AutoSizeMode.GrowAndShrink;
                    var choices = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12) };
                    box.Controls.Add(choices);
                    foreach (string type in new[] { "blank", "odt", "rtf", "doc", "sheet", "ods", "xls", "presentation", "odp", "ppt", "text", "minutes", "budget", "slides" }) {
                        var choice = HomeButton(TemplateLabel(type),false);
                        choice.Name=type;choice.DialogResult=DialogResult.OK;
                        string selected = type;
                        choice.Click += delegate { box.Tag = selected; };
                        choices.Controls.Add(choice);
                    }
                    var cancel = HomeButton(L("Cancel"),false);cancel.DialogResult=DialogResult.Cancel;
                    choices.Controls.Add(cancel); box.CancelButton = cancel;
                    if (box.ShowDialog(this) == DialogResult.OK && box.Tag != null) await OpenDocument(null, (string)box.Tag);
                }
                break;
            case "open": await PickDocuments(); break;
            case "findFile": await FindHomeFile(); break;
            case "save":
            case "saveAs":
            case "copy":
                if (homeSelected) break;
                if (tab != null && tab.ImageView != null) { await tab.ImageView.SaveImage(action == "copy"); break; }
                if (tab != null && tab.PdfView != null) { await tab.PdfView.SavePdf(action); break; }
                if (tab != null && !tab.Busy && !tab.ReadOnly) {
                    bool update = action == "save" && tab.HasSaveTarget;
                    string path = update ? tab.FilePath : ChooseDestination(tab,action=="copy");
                    if (path != null && await SaveDocument(tab, path, update ? "update" : action == "copy" ? "save_copy" : "save"))
                        message.Text = update ? L("Saved. Previous version retained beside the file.") : L("File saved");
                }
                break;
            case "close": await CloseDocument(tab); break;
            case "writerSearch": await FindAndReplace(tab); break;
            case "writerTable": await InsertWriterTable(tab); break;
            case "writerComment": await AddWriterComment(tab); break;
            case "writerPicture": await InsertWriterPicture(tab); break;
            case "writerTrack": await TrackWriterChanges(tab); break;
            case "writerSpell": await CheckWriterWord(tab); break;
            case "arabic":
                if (arabicMenu.Available && arabicMenu.Enabled) {
                    tools.Focus();
                    if (arabicMenu.Placement == ToolStripItemPlacement.Overflow) tools.OverflowButton.ShowDropDown();
                    arabicMenu.ShowDropDown();
                }
                break;
            case "next":case "previous":
                homeSelected=false; RefreshUI();
                if (tabs.Pages.Count > 1) tabs.SelectPage(tabs.Pages[(tabs.Pages.IndexOf(Current) + tabs.Pages.Count + (action=="next" ? 1 : -1)) % tabs.Pages.Count]);
                break;
            case "findTab":case "reopenTab": await TabCommand(action,tab);break;
            case "fullScreen":case "distractionFree": WorkspaceViewCommand(action);break;
            case "language":
                // Applying RTL can recreate ToolStrip handles. Let the ribbon
                // finish dispatching the click before rebuilding its layout.
                await Task.Yield();
                if (closing || IsDisposed) break;
                journal.Write("workspace language switch start");
                SetWorkspaceLanguage(!arabic);
                NewHome();
                journal.Write("workspace language switch layout complete");
                await FocusTab(Current);
                break;
            case "home": homeSelected = true; NewHome(); break;
            case "settings": Settings(); break;
            case "search": await FindTool(); break;
            case "star":
                if(tab != null && tab.FilePath != null) {
                    WorkspaceSettings.Update("Favorites",tab.FilePath,!WorkspaceSettings.Paths("Favorites").Contains(tab.FilePath,StringComparer.OrdinalIgnoreCase));
                    NewHome();
                }
                break;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if(keyData==(Keys.Control | Keys.H) && CanUseWriterTools(Current)) {
            BeginInvoke((Action)(async delegate {await Command("writerSearch");}));
            return true;
        }
        if(keyData==(Keys.Control | Keys.F7) && CanUseWriterTools(Current)) {
            BeginInvoke((Action)(async delegate {await Command("writerSpell");}));
            return true;
        }
        if(keyData==(Keys.Control | Keys.Alt | Keys.Shift | Keys.F11) || keyData==(Keys.Control | Keys.Alt | Keys.Shift | Keys.F12)) {
            WorkspaceViewCommand((keyData & Keys.KeyCode)==Keys.F11 ? "fullScreen" : "distractionFree");
            return true;
        }
        if ((keyData & Keys.Modifiers)==(Keys.Control | Keys.Shift)) {
            string action=null;
            switch(keyData & Keys.KeyCode) {
                case Keys.S: action="saveAs";break;
                case Keys.A: action="findTab";break;
                case Keys.T: action="reopenTab";break;
                case Keys.E: if(WriterPackageFormat(Current) && CanUseWriterTools(Current)) action="writerTrack";break;
                case Keys.Tab: action="previous";break;
            }
            if(action!=null) {
                BeginInvoke((Action)(async delegate { await Command(action); }));
                return true;
            }
        }
        var keys = new[] { Keys.N, Keys.O, Keys.S, Keys.W, Keys.Tab, Keys.K, Keys.P };
        int i = Array.IndexOf(keys, keyData & Keys.KeyCode);
        if ((keyData & Keys.Modifiers) == Keys.Control && i >= 0) {
            BeginInvoke((Action)(async delegate { await Command(new[] { "new", "open", "save", "close", "next", "search", "print" }[i]); }));
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    async void OnClosing(object sender, FormClosingEventArgs e)
    {
        if (finished) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        try
        {
            var workspace=rememberWorkspace ? CaptureWorkspace() : null;
            foreach (DocumentTab tab in tabs.Pages.ToArray())
            {
                if (tab.PrintCancel != null) tab.PrintCancel.Cancel();
                if (tab.Opening) { if (!await CloseDocument(tab)) return; continue; }
                await tab.WhenIdle;
                if (!tab.IsDisposed && !await CloseDocument(tab)) return;
            }
            await StopAutomation();
            if (exportResult != null) {
                Task<string> end = exportResult.Task;
                await exports.Call(new { cmd = "cancel" });
                await end;
            }
            trimTimer.Dispose();
            await TrimIdle(true);
            await Task.Run((Action)exports.Dispose);
            if (batchWorker != null) await Task.Run((Action)batchWorker.Dispose);
            CleanArchiveStage();
            recoveryTimer.Dispose();
            if(workspace!=null) SaveWorkspace(workspace);
            journal.Dispose();
            finished = true;
            BeginInvoke((Action)Close);
        }
        catch (Exception ex) { Error(ex); }
        finally { closing = false; }
    }
}

internal static class Program
{
    [STAThread] static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length > 0 && (args[0] == "--preview-snapshot" || args[0] == "--print-snapshot")) {
            int parentId;
            long parentStarted;
            Environment.ExitCode = args.Length == 4 && Int32.TryParse(args[2], out parentId) && Int64.TryParse(args[3], out parentStarted)
                ? Shell.RunPrinter(args[1], args[0] == "--preview-snapshot", parentId, parentStarted) : 4;
            return;
        }
        var shell = new Shell();
        if (args.Length == 2 && args[0] == "--run-recipe") {
            // Started by a scheduled task the person created in Mo Automation.
            shell.WindowState = FormWindowState.Minimized;
            shell.Shown += async delegate {
                string outcome = await shell.RunUnattended(args[1], "schedule");
                Environment.ExitCode = outcome == "done" || outcome == "nothing" || outcome == "waiting" ? 0 : 1;
                shell.Close();
            };
            Application.Run(shell);
            return;
        }
        shell.Shown += async delegate { await shell.StartAutomation(); };
        shell.Shown += async delegate { foreach (string path in args) await shell.OpenDocument(Path.GetFullPath(path)); };
        Application.Run(shell);
    }
}
