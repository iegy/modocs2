using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

// R11 PDF editing: page organization, assembly, highlights, notes, undo/redo
// and protected publication. The private pdf_view worker owns the document;
// the opened original is never rewritten.
internal sealed partial class PdfViewer
{
    readonly DocumentTab tab;
    readonly Shell shell;
    readonly Action refresh;
    ToolStripItem organize, highlight, addNote, undo, redo, savePdf;
    int position, saved, undoCount, redoCount, renderedWidth, renderedHeight;
    bool placingNote, editing;
    string ownedDigest;
    internal bool Dirty { get { return position != saved; } }
    internal int PageCount { get { return pages; } }
    internal int CurrentPage { get { return page; } }
    internal string LastEditError { get; private set; }
    internal bool Editing { get { return editing || rendering; } }
    internal string PageText { get { return pageText; } }
    internal void Select(int start, int end) { SelectRange(start, end); UpdateEditState(); }

    void AddEditCommands() {
        organize = WorkspaceText.AddCommand(bar,"Organize pages…");
        organize.Click += delegate { OrganizePages(); };
        highlight = WorkspaceText.AddCommand(bar,"Highlight");
        highlight.Click += async delegate { await HighlightSelection(); };
        addNote = WorkspaceText.AddCommand(bar,"Add note");
        addNote.Click += delegate { if (placingNote) EndNotePlacement(); else BeginNotePlacement(); };
        undo = WorkspaceText.AddCommand(bar,"Undo");
        undo.Click += async delegate { await Step(true); };
        redo = WorkspaceText.AddCommand(bar,"Redo");
        redo.Click += async delegate { await Step(false); };
        savePdf = WorkspaceText.AddCommand(bar,"Save PDF as…");
        savePdf.Click += async delegate { await SavePdf("saveAs"); };
        AddAdvancedCommands();
    }

    void UpdateEditState() {
        if (undo == null) return;
        bool idle = !editing && !rendering && !stopping;
        undo.Enabled = idle && undoCount > 0;
        redo.Enabled = idle && redoCount > 0;
        organize.Enabled = addNote.Enabled = idle && Editable;
        savePdf.Enabled = idle;
        highlight.Enabled = idle && Editable && selectionEnd > selectionStart;
        UpdateAdvancedState(idle);
        addNote.Text = addNote.AccessibleName = WorkspaceText.Get(placingNote ? "Cancel note" : "Add note", arabic);
        if (tab != null && tab.Dirty != Dirty) { tab.Dirty = Dirty; refresh(); }
    }

    // Run one worker edit, then show the resulting page. A failed edit is
    // rolled back by the worker; the view keeps the last good state.
    internal async Task<bool> Edit(object request, int showPage) {
        if (editing || rendering || stopping) return false;
        editing = true; LastEditError = null;
        if (tab != null) { tab.Busy = true; refresh(); }
        UpdateEditState();
        try {
            var reply = await worker.Call(request);
            ApplyHistory(reply, 1);
            pages = Convert.ToInt32(reply["pages"]);
            editing = false;
            await Render(Math.Max(0, Math.Min(showPage, pages - 1)), zoom);
            return true;
        } catch (Exception ex) {
            LastEditError = ex.Message + (ex.Data.Contains("detail") ? ": " + ex.Data["detail"] : "");
            if (!stopping) state.Text = WorkspaceText.Get(LastEditError.Contains("Keep at least one page")
                ? "Keep at least one page." : "Could not edit this PDF.", arabic);
            return false;
        } finally {
            editing = false;
            if (tab != null && !IsDisposed) { tab.Busy = false; refresh(); }
            if (!IsDisposed) UpdateEditState();
        }
    }

    void ApplyHistory(Dictionary<string, object> reply, int direction) {
        if (direction > 0) { if (saved > position) saved = -1; position++; }
        else position += direction;
        undoCount = Convert.ToInt32(reply["undo"]);
        redoCount = Convert.ToInt32(reply["redo"]);
    }

    internal async Task Step(bool back) {
        if (editing || rendering || stopping || (back ? undoCount : redoCount) == 0) return;
        editing = true;
        if (tab != null) { tab.Busy = true; refresh(); }
        UpdateEditState();
        try {
            var reply = await worker.Call(new { cmd = back ? "undo" : "redo" });
            if (back) ApplyHistory(reply, -1);
            else { position++; undoCount = Convert.ToInt32(reply["undo"]); redoCount = Convert.ToInt32(reply["redo"]); }
            pages = Convert.ToInt32(reply["pages"]);
            editing = false;
            await Render(Math.Min(page, pages - 1), zoom);
        } catch (Exception) {
            if (!stopping) state.Text = WorkspaceText.Get("Could not edit this PDF.", arabic);
        } finally {
            editing = false;
            if (tab != null && !IsDisposed) { tab.Busy = false; refresh(); }
            if (!IsDisposed) UpdateEditState();
        }
    }

    internal Task<bool> HighlightSelection(string color = "yellow") {
        if (selectionEnd <= selectionStart) {
            state.Text = WorkspaceText.Get("Select text to highlight first.", arabic);
            return Task.FromResult(false);
        }
        return Edit(new { cmd = "highlight", page, start = selectionStart, end = selectionEnd, color }, page);
    }

    void BeginNotePlacement() {
        EndAreaMode();
        placingNote = true;
        picture.Cursor = Cursors.Cross;
        state.Text = WorkspaceText.Get("Click the page where the note should go.", arabic);
        UpdateEditState();
    }

    void EndNotePlacement() {
        placingNote = false;
        picture.Cursor = Cursors.IBeam;
        UpdateEditState();
    }

    async Task PlaceNote(Point location) {
        if (picture.Image == null) return;
        var point = ToPixels(location);
        EndNotePlacement();
        string note = AskNote();
        if (note != null) await AddNoteAt(point.X, point.Y, note);
    }

    // Pixel coordinates on the rendered bitmap; the worker maps them through
    // the page rotation into PDF space.
    internal Task<bool> AddNoteAt(int x, int y, string note) {
        return Edit(new { cmd = "note", page, px = x, py = y, width = renderedWidth, height = renderedHeight, text = note }, page);
    }

    string AskNote() {
        using (var box = new Form { Name = "PdfNote", Text = WorkspaceText.Get("Note", arabic), StartPosition = FormStartPosition.CenterParent,
            Size = new Size(420, 260), MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.FixedDialog,
            RightToLeft = arabic ? RightToLeft.Yes : RightToLeft.No, RightToLeftLayout = arabic,
            AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96, 96) }) {
            var input = new TextBox { Name = "noteText", Multiline = true, Dock = DockStyle.Fill, MaxLength = 4000, ScrollBars = ScrollBars.Vertical,
                AccessibleName = WorkspaceText.Get("Note", arabic), RightToLeft = arabic ? RightToLeft.Yes : RightToLeft.No };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
            var ok = new Button { Name = "confirm", Text = WorkspaceText.Get("Add note", arabic), DialogResult = DialogResult.OK, AutoSize = true };
            var cancel = new Button { Name = "cancel", Text = WorkspaceText.Get("Cancel", arabic), DialogResult = DialogResult.Cancel, AutoSize = true };
            actions.Controls.Add(ok); actions.Controls.Add(cancel);
            box.Controls.Add(input); box.Controls.Add(actions);
            box.AcceptButton = null; box.CancelButton = cancel;
            if (shell != null) shell.Colorize(box);
            return box.ShowDialog(this) == DialogResult.OK && input.Text.Trim().Length > 0 ? input.Text : null;
        }
    }

    string ChoosePdf(string suggestion) {
        using (var dialog = new SaveFileDialog { Filter = "PDF|*.pdf", DefaultExt = "pdf", AddExtension = true,
            Title = WorkspaceText.Get("Save PDF as…", arabic), FileName = suggestion }) {
            dialog.FileOk += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                if (File.Exists(dialog.FileName) || !dialog.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) {
                    e.Cancel = true;
                    MessageBox.Show(dialog.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                        ? WorkspaceText.Get("Choose an unused name to protect the existing file.", arabic)
                        : WorkspaceText.Get("Choose a PDF file name.", arabic), "MoDocs");
                }
            };
            return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
        }
    }

    string BaseName { get { return Path.GetFileNameWithoutExtension(tab != null && tab.Title != null ? tab.Title : path); } }

    // save: update the PDF this tab published earlier (previous version kept),
    // otherwise behave like Save as. Never rewrites the originally opened file.
    internal async Task<bool> SavePdf(string action, string target = null) {
        if (editing || rendering || stopping) return false;
        bool update = action == "save" && ownedDigest != null && target == null;
        if (target == null) target = update ? tab.FilePath : ChoosePdf(BaseName + WorkspaceText.Get(" - copy", arabic) + ".pdf");
        if (target == null) return false;
        editing = true;
        if (tab != null) { tab.Busy = true; refresh(); }
        UpdateEditState();
        try {
            var reply = await worker.Call(SaveRequest(target, update ? ownedDigest : null));
            if (action != "copy") {
                ownedDigest = (string)reply["digest"];
                saved = position;
                if (tab != null) { tab.FilePath = target; tab.Title = Path.GetFileName(target); tab.HasSaveTarget = true; }
            }
            state.Text = WorkspaceText.Get(update ? "Saved. Previous version retained beside the file." : "File saved", arabic);
            return true;
        } catch (Exception) {
            if (!stopping) state.Text = WorkspaceText.Get("Could not save. Choose a new filename.", arabic);
            return false;
        } finally {
            editing = false;
            if (tab != null && !IsDisposed) { tab.Busy = false; refresh(); }
            if (!IsDisposed) UpdateEditState();
        }
    }

    internal async Task<bool> Export(object request) {
        if (editing || rendering || stopping) return false;
        editing = true;
        UpdateEditState();
        try { await worker.Call(request); return true; }
        catch (Exception) {
            if (!stopping) state.Text = WorkspaceText.Get("Could not save. Choose a new filename.", arabic);
            return false;
        } finally { editing = false; if (!IsDisposed) UpdateEditState(); }
    }

    internal async Task<List<Dictionary<string, object>>> DescribePages() {
        var reply = await worker.Call(new { cmd = "describe" });
        return ((System.Collections.IEnumerable)reply["pages"]).Cast<Dictionary<string, object>>().ToList();
    }

    internal async Task<Bitmap> Thumbnail(int index) {
        await worker.Call(new { cmd = "thumbnail", page = index });
        return await Task.Run(delegate {
            using (var output = new Bitmap(Path.Combine(worker.Session, "thumb.bmp"))) return new Bitmap(output);
        });
    }

    internal async Task<List<string>> Annotations(int index) {
        var reply = await worker.Call(new { cmd = "annotations", page = index });
        return ((System.Collections.IEnumerable)reply["annotations"]).Cast<Dictionary<string, object>>()
            .Select(a => (string)a["kind"] + ":" + (string)a["contents"]).ToList();
    }

    // Parse "1-3, 5, 7-8" (Latin or Arabic-Indic digits, comma or Arabic comma)
    // into zero-based inclusive ranges; null when invalid.
    internal static List<int[]> ParseRanges(string text, int count) {
        if (text == null) return null;
        var digits = new System.Text.StringBuilder();
        foreach (char c in text) {
            if (c >= '٠' && c <= '٩') digits.Append((char)('0' + c - '٠'));
            else if (c >= '۰' && c <= '۹') digits.Append((char)('0' + c - '۰'));
            else if (c == '،' || c == ';') digits.Append(',');
            else if (c == '–' || c == '—') digits.Append('-');
            else digits.Append(c);
        }
        var result = new List<int[]>();
        foreach (string raw in digits.ToString().Split(',')) {
            string part = raw.Trim();
            if (part.Length == 0) continue;
            string[] ends = part.Split('-');
            int first, last;
            if (ends.Length > 2 || !int.TryParse(ends[0].Trim(), out first)) return null;
            if (ends.Length == 1) last = first;
            else if (!int.TryParse(ends[1].Trim(), out last)) return null;
            if (first < 1 || last < first || last > count) return null;
            result.Add(new[] { first - 1, last - 1 });
        }
        return result.Count == 0 || result.Count > 500 ? null : result;
    }

    void OrganizePages() {
        if (editing || rendering || stopping) return;
        EndNotePlacement();
        using (var organizer = new PdfPageOrganizer(this, arabic)) {
            if (shell != null) shell.Colorize(organizer);
            organizer.ShowDialog(this);
        }
    }

    internal string Text_(string key) { return WorkspaceText.Get(key, arabic); }
    internal string SourcePath { get { return path; } }
}

// Accessible page organizer: a virtual list of pages with a focused-page
// preview, keyboard operable, mirrored for Arabic.
internal sealed class PdfPageOrganizer : Form
{
    readonly PdfViewer viewer;
    readonly ListView list = new ListView { Name = "pages", View = View.Details, FullRowSelect = true, HideSelection = false,
        VirtualMode = true, Dock = DockStyle.Fill, MultiSelect = true };
    readonly PictureBox preview = new PictureBox { Name = "preview", Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
    readonly Label status = new Label { Name = "status", Dock = DockStyle.Bottom, AutoSize = false, Height = 26, TextAlign = ContentAlignment.MiddleLeft };
    readonly FlowLayoutPanel actions = new FlowLayoutPanel { Dock = DockStyle.Right, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Width = 190, Padding = new Padding(6) };
    List<Dictionary<string, object>> pages = new List<Dictionary<string, object>>();
    int previewVersion;
    bool busy;
    internal int Completed { get; private set; }

    internal PdfPageOrganizer(PdfViewer owner, bool arabic) {
        viewer = owner;
        Name = "PdfPageOrganizer";
        Text = owner.Text_("Organize pages");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(820, 560);
        MinimumSize = new Size(560, 400);
        ShowInTaskbar = false; MinimizeBox = false;
        RightToLeft = arabic ? RightToLeft.Yes : RightToLeft.No; RightToLeftLayout = arabic;
        AutoScaleMode = AutoScaleMode.Dpi; AutoScaleDimensions = new SizeF(96, 96);
        KeyPreview = true;
        list.AccessibleName = owner.Text_("Pages");
        list.Columns.Add(owner.Text_("Page"), 120);
        list.Columns.Add(owner.Text_("Size"), 140);
        list.Columns.Add(owner.Text_("Rotation"), 90);
        list.Columns.Add(owner.Text_("Annotations"), 100);
        list.RetrieveVirtualItem += delegate(object sender, RetrieveVirtualItemEventArgs e) {
            var p = pages[e.ItemIndex];
            e.Item = new ListViewItem(new[] {
                String.Format(owner.Text_("Page {0}"), e.ItemIndex + 1),
                String.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0} × {1:0} pt", Convert.ToDouble(p["width"]), Convert.ToDouble(p["height"])),
                Convert.ToInt32(p["rotation"]) + "°",
                Convert.ToInt32(p["annotations"]).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        };
        list.SelectedIndexChanged += async delegate { await ShowPreview(); };
        preview.AccessibleName = owner.Text_("Page preview");
        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 420, FixedPanel = FixedPanel.None };
        split.Panel1.Controls.Add(list);
        split.Panel2.Controls.Add(preview);
        Add("rotateLeft", "Rotate left", async delegate { await Run(new { cmd = "rotate", pages = Selected(), delta = -90 }, First()); }, true);
        Add("rotateRight", "Rotate right", async delegate { await Run(new { cmd = "rotate", pages = Selected(), delta = 90 }, First()); }, true);
        Add("moveEarlier", "Move earlier", async delegate { await MoveBy(-1); }, true);
        Add("moveLater", "Move later", async delegate { await MoveBy(1); }, true);
        Add("deletePages", "Delete pages", async delegate { await Run(new { cmd = "delete", pages = Selected() }, Math.Max(0, First() - 1)); }, true);
        Add("insertPdf", "Insert PDF…", async delegate { await InsertPdf(); }, false);
        Add("extractPages", "Extract pages…", async delegate { await ExtractPages(); }, true);
        Add("splitPdf", "Split…", async delegate { await SplitPdf(); }, false);
        Add("undoPages", "Undo", async delegate { await viewer.Step(true); await Reload(First()); }, false);
        Add("redoPages", "Redo", async delegate { await viewer.Step(false); await Reload(First()); }, false);
        var close = new Button { Name = "close", Text = owner.Text_("Close"), AutoSize = true, DialogResult = DialogResult.Cancel, Margin = new Padding(3, 12, 3, 3) };
        actions.Controls.Add(close);
        CancelButton = close;
        Controls.Add(split); Controls.Add(actions); Controls.Add(status);
        Shown += async delegate { await Reload(viewer.CurrentPage); };
        KeyDown += async delegate(object sender, KeyEventArgs e) {
            if (busy || !list.Focused) return;
            if (e.KeyCode == Keys.Delete) { e.Handled = true; await Run(new { cmd = "delete", pages = Selected() }, Math.Max(0, First() - 1)); }
            else if (e.Control && e.KeyCode == Keys.Up) { e.Handled = true; await MoveBy(-1); }
            else if (e.Control && e.KeyCode == Keys.Down) { e.Handled = true; await MoveBy(1); }
            else if (e.Control && e.KeyCode == Keys.R) { e.Handled = true; await Run(new { cmd = "rotate", pages = Selected(), delta = e.Shift ? -90 : 90 }, First()); }
            else if (e.Control && e.KeyCode == Keys.A) { e.Handled = true; for (int i = 0; i < pages.Count; i++) list.SelectedIndices.Add(i); }
        };
    }

    void Add(string name, string label, EventHandler click, bool needsSelection) {
        var button = new Button { Name = name, Text = viewer.Text_(label), AutoSize = false, Width = 170, Height = 32, Tag = needsSelection };
        button.Click += click;
        actions.Controls.Add(button);
    }

    List<int> Selected() { return list.SelectedIndices.Cast<int>().OrderBy(i => i).ToList(); }
    int First() { var s = Selected(); return s.Count > 0 ? s[0] : 0; }

    void SetBusy(bool value) {
        busy = value;
        bool any = list.SelectedIndices.Count > 0;
        foreach (Control c in actions.Controls) {
            var b = c as Button;
            if (b == null || b.Name == "close") continue;
            b.Enabled = !busy && (!(b.Tag is bool) || !(bool)b.Tag || any);
        }
        list.Enabled = !busy;
        UseWaitCursor = busy;
    }

    internal async Task Reload(int focus) {
        SetBusy(true);
        try {
            pages = await viewer.DescribePages();
            list.VirtualListSize = pages.Count;
            list.SelectedIndices.Clear();
            focus = Math.Max(0, Math.Min(focus, pages.Count - 1));
            if (pages.Count > 0) {
                list.SelectedIndices.Add(focus);
                list.FocusedItem = list.Items[focus];
                list.EnsureVisible(focus);
            }
            list.Invalidate();
            status.Text = String.Format(viewer.Text_("{0} pages"), pages.Count);
        } catch (Exception) { status.Text = viewer.Text_("Could not edit this PDF."); }
        finally { SetBusy(false); }
        await ShowPreview();
    }

    async Task ShowPreview() {
        int version = ++previewVersion;
        var selection = Selected();
        if (selection.Count == 0 || busy) { SetBusy(busy); return; }
        SetBusy(false);
        try {
            var image = await viewer.Thumbnail(list.FocusedItem != null ? list.FocusedItem.Index : selection[0]);
            if (version != previewVersion || IsDisposed) { image.Dispose(); return; }
            var old = preview.Image; preview.Image = image; if (old != null) old.Dispose();
        } catch (Exception) { }
    }

    async Task Run(object request, int focus) {
        if (busy || Selected().Count == 0) return;
        SetBusy(true);
        bool ok = await viewer.Edit(request, focus);
        SetBusy(false);
        await Reload(focus);
        if (!ok) status.Text = viewer.Text_(viewer.LastEditError != null && viewer.LastEditError.Contains("Keep at least one page")
            ? "Keep at least one page." : "Could not edit this PDF.");
        Completed++;
    }

    async Task MoveBy(int direction) {
        var selection = Selected();
        if (selection.Count == 0) return;
        int to = selection[0] + direction;
        if (to < 0 || to > pages.Count - selection.Count) return;
        await Run(new { cmd = "move", pages = selection, to }, to);
        list.SelectedIndices.Clear();
        for (int i = 0; i < selection.Count; i++) list.SelectedIndices.Add(to + i);
    }

    async Task InsertPdf() {
        using (var dialog = new OpenFileDialog { Filter = "PDF|*.pdf", Title = viewer.Text_("Insert PDF…") }) {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            int at = Selected().Count > 0 ? Selected().Last() + 1 : pages.Count;
            SetBusy(true);
            bool ok = await viewer.Edit(new { cmd = "insert", source = dialog.FileName, at }, at);
            SetBusy(false);
            await Reload(at);
            if (!ok) status.Text = viewer.Text_("Could not open this PDF.");
        }
    }

    string ChooseNew(string suggestion) {
        using (var dialog = new SaveFileDialog { Filter = "PDF|*.pdf", DefaultExt = "pdf", AddExtension = true, FileName = suggestion }) {
            dialog.FileOk += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                if (File.Exists(dialog.FileName)) { e.Cancel = true; MessageBox.Show(viewer.Text_("Choose an unused name to protect the existing file."), "MoDocs"); }
            };
            return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
        }
    }

    async Task ExtractPages() {
        var selection = Selected();
        if (selection.Count == 0) return;
        string target = ChooseNew(Path.GetFileNameWithoutExtension(viewer.SourcePath) + " - " + viewer.Text_("pages") + ".pdf");
        if (target == null) return;
        SetBusy(true);
        bool ok = await viewer.Export(new { cmd = "extract", pages = selection, path_out = target });
        SetBusy(false);
        status.Text = viewer.Text_(ok ? "File saved" : "Could not save. Choose a new filename.");
    }

    async Task SplitPdf() {
        string ranges = PromptRanges();
        if (ranges == null) return;
        var parsed = PdfViewer.ParseRanges(ranges, pages.Count);
        if (parsed == null) { status.Text = String.Format(viewer.Text_("Enter pages between 1 and {0}, for example 3-7."), pages.Count); return; }
        string target = ChooseNew(Path.GetFileNameWithoutExtension(viewer.SourcePath) + ".pdf");
        if (target == null) return;
        string folder = Path.GetDirectoryName(target), stem = Path.GetFileNameWithoutExtension(target);
        var outputs = parsed.Select((r, i) => Path.Combine(folder, stem + "-" + (i + 1) + ".pdf")).ToList();
        if (outputs.Any(File.Exists)) { status.Text = viewer.Text_("Choose an unused name to protect the existing file."); return; }
        SetBusy(true);
        bool ok = await viewer.Export(new { cmd = "split", ranges = parsed, paths_out = outputs });
        SetBusy(false);
        status.Text = ok ? String.Format(viewer.Text_("{0} files created"), outputs.Count) : viewer.Text_("Could not save. Choose a new filename.");
    }

    string PromptRanges() {
        using (var box = new Form { Name = "PdfSplitRanges", Text = viewer.Text_("Split…"), StartPosition = FormStartPosition.CenterParent,
            Size = new Size(420, 170), FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
            RightToLeft = RightToLeft, RightToLeftLayout = RightToLeftLayout, AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96, 96) }) {
            var label = new Label { Text = viewer.Text_("Pages for each file, for example 1-3, 4-8"), Dock = DockStyle.Top, Height = 34, Padding = new Padding(8, 8, 8, 0) };
            var input = new TextBox { Name = "ranges", Dock = DockStyle.Top, AccessibleName = label.Text };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
            var ok = new Button { Name = "confirm", Text = viewer.Text_("Split…"), DialogResult = DialogResult.OK, AutoSize = true };
            var cancel = new Button { Name = "cancel", Text = viewer.Text_("Cancel"), DialogResult = DialogResult.Cancel, AutoSize = true };
            actions.Controls.Add(ok); actions.Controls.Add(cancel);
            box.Controls.Add(input); box.Controls.Add(label); box.Controls.Add(actions);
            box.AcceptButton = ok; box.CancelButton = cancel;
            return box.ShowDialog(this) == DialogResult.OK ? input.Text : null;
        }
    }

    protected override void Dispose(bool disposing) {
        if (disposing && preview.Image != null) { var image = preview.Image; preview.Image = null; image.Dispose(); }
        base.Dispose(disposing);
    }
}
