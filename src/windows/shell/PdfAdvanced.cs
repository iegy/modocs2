using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using System.Windows.Forms;

// R12 advanced PDF: password opening, protection and cleaning on save,
// watermark, page numbers, true redaction, Mo Privacy Shield, form filling,
// handwritten (image) and digital (certificate) signatures, signature
// verification, Mo Smart Compare and text export. The pdf_view worker does
// the document work; this file only collects choices and shows results.
internal sealed partial class PdfViewer
{
    enum AreaMode { None, Redact, Handwriting }

    internal sealed class SignatureCheck {
        public string Signer, Time, Reason, SubFilter;
        public bool Supported, Intact, Trusted, WholeFile;
    }

    ToolStripDropDownButton tools;
    ToolStripItem protect, watermarkItem, numbersItem, redactSelection, redactArea, redactWords, privacyItem,
        formItem, signHand, signDigital, verifyItem, compareItem, exportTextItem;
    string openPassword;
    Dictionary<string, object> security;
    readonly Dictionary<string, object> saveOptions = new Dictionary<string, object>();
    AreaMode areaMode;
    Point areaStart;
    Rectangle areaBox;
    bool areaDragging;
    Bitmap pendingInk;

    internal bool Editable { get { return Flag("editable", true); } }
    internal bool Encrypted { get { return Flag("encrypted", false); } }
    bool Extractable { get { return !Encrypted || Flag("owner", false) || Flag("extractable", true); } }
    bool Flag(string key, bool fallback) {
        return security == null || !security.ContainsKey(key) ? fallback : Convert.ToBoolean(security[key]);
    }
    internal IDictionary<string, object> SaveOptions { get { return saveOptions; } }
    internal Size RenderedSize { get { return new Size(renderedWidth, renderedHeight); } }

    void AddAdvancedCommands() {
        tools = new ToolStripDropDownButton("PDF tools") { Tag = "PDF tools", Name = "pdfTools" };
        var menu = tools.DropDown;
        protect = WorkspaceText.AddCommand(menu, "Protect and clean…");
        protect.Click += delegate { ProtectDialog(); };
        menu.Items.Add(new ToolStripSeparator());
        watermarkItem = WorkspaceText.AddCommand(menu, "Watermark…");
        watermarkItem.Click += async delegate { await WatermarkDialog(); };
        numbersItem = WorkspaceText.AddCommand(menu, "Page numbers…");
        numbersItem.Click += async delegate { await NumbersDialog(); };
        menu.Items.Add(new ToolStripSeparator());
        redactSelection = WorkspaceText.AddCommand(menu, "Redact selected text");
        redactSelection.Click += async delegate { await RedactSelection(); };
        redactArea = WorkspaceText.AddCommand(menu, "Redact an area");
        redactArea.Click += delegate { ToggleArea(AreaMode.Redact); };
        redactWords = WorkspaceText.AddCommand(menu, "Redact every match…");
        redactWords.Click += async delegate { await RedactWordsDialog(); };
        privacyItem = WorkspaceText.AddCommand(menu, "Mo Privacy Shield…");
        privacyItem.Click += async delegate { await PrivacyDialog(); };
        menu.Items.Add(new ToolStripSeparator());
        formItem = WorkspaceText.AddCommand(menu, "Fill form…");
        formItem.Click += async delegate { await FormDialog(); };
        signHand = WorkspaceText.AddCommand(menu, "Handwritten signature…");
        signHand.Click += delegate { if (areaMode == AreaMode.Handwriting) EndAreaMode(); else HandwritingDialog(); };
        signDigital = WorkspaceText.AddCommand(menu, "Digital signature…");
        signDigital.Click += async delegate { await DigitalSignDialog(); };
        verifyItem = WorkspaceText.AddCommand(menu, "Verify signatures…");
        verifyItem.Click += async delegate { await VerifyDialog(); };
        menu.Items.Add(new ToolStripSeparator());
        compareItem = WorkspaceText.AddCommand(menu, "Mo Smart Compare…");
        compareItem.Click += async delegate { await CompareDialog(); };
        exportTextItem = WorkspaceText.AddCommand(menu, "Export text…");
        exportTextItem.Click += async delegate { await ExportTextDialog(); };
        bar.Items.Add(tools);
        picture.Paint += PaintArea;
    }

    void UpdateAdvancedState(bool idle) {
        if (tools == null) return;
        WorkspaceText.SetLanguage(tools.DropDown, arabic);
        tools.Text = WorkspaceText.Get("PDF tools", arabic);
        tools.Enabled = idle;
        foreach (var item in new[] { watermarkItem, numbersItem, redactArea, redactWords, formItem, signHand, signDigital })
            item.Enabled = idle && Editable;
        redactSelection.Enabled = idle && Editable && selectionEnd > selectionStart;
        protect.Enabled = idle && Editable;
        exportTextItem.Enabled = idle && Extractable;
        privacyItem.Enabled = compareItem.Enabled = verifyItem.Enabled = idle;
        redactArea.Text = WorkspaceText.Get(areaMode == AreaMode.Redact ? "Cancel area" : "Redact an area", arabic);
        signHand.Text = WorkspaceText.Get(areaMode == AreaMode.Handwriting ? "Cancel signature" : "Handwritten signature…", arabic);
        if (savePdf != null) savePdf.Enabled = idle && Editable;
    }

    // ---- Opening ------------------------------------------------------------

    // Render the first page, asking for a password when the PDF needs one.
    // The worker keeps its snapshot, so a retry does not copy the file again.
    internal async Task Open() {
        bool retry = false;
        while (true) {
            try { await Render(0, 100); break; }
            catch (IOException ex) {
                if (ex.Message != "PasswordRequired" || stopping) throw;
                string given = AskPassword(retry);
                if (given == null) {
                    if (tab != null) tab.CancelOpen = true;
                    throw new OperationCanceledException();
                }
                openPassword = given; retry = true;
            }
        }
        try { security = await worker.Call(new { cmd = "security" }); }
        catch (IOException) { security = null; }
        if (Encrypted && Editable) {
            // Keep the protection on saved copies unless the owner changes it.
            saveOptions["password"] = openPassword;
            state.Text = Text_("Protected PDF. Saved copies keep the same password.");
        } else if (!Editable) {
            state.Text = Text_("View only: the document owner restricted editing.");
        }
        UpdateEditState();
    }

    string AskPassword(bool wrong) {
        return Ask("PdfPassword", Text_("Protected PDF"),
            Text_(wrong ? "Wrong password. Try again." : "This PDF is protected. Enter its password to open it."),
            Text_("Open"), "", true, 127);
    }

    // ---- Dialog helpers -----------------------------------------------------

    Form Dialog(string name, string title, int width, int height) {
        var box = new Form { Name = name, Text = title, StartPosition = FormStartPosition.CenterParent,
            Size = new Size(width, height), MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.FixedDialog, RightToLeft = arabic ? RightToLeft.Yes : RightToLeft.No,
            RightToLeftLayout = arabic, AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96, 96) };
        return box;
    }

    FlowLayoutPanel Actions(Form box, string confirm, out Button ok) {
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
        ok = new Button { Name = "confirm", Text = confirm, DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Name = "cancel", Text = Text_("Cancel"), DialogResult = DialogResult.Cancel, AutoSize = true };
        actions.Controls.Add(ok); actions.Controls.Add(cancel);
        box.AcceptButton = ok; box.CancelButton = cancel;
        return actions;
    }

    DialogResult ShowModal(Form box) {
        if (shell != null) shell.Colorize(box);
        IWin32Window owner = (IWin32Window)FindForm() ?? shell;
        return owner == null ? box.ShowDialog() : box.ShowDialog(owner);
    }

    string Ask(string name, string title, string prompt, string confirm, string initial, bool secret, int limit) {
        using (var box = Dialog(name, title, 440, 180)) {
            var label = new Label { Text = prompt, Dock = DockStyle.Top, Height = 44, Padding = new Padding(8, 8, 8, 0) };
            var input = new TextBox { Name = "answer", Dock = DockStyle.Top, Text = initial, MaxLength = limit,
                UseSystemPasswordChar = secret, AccessibleName = prompt };
            Button ok;
            var actions = Actions(box, confirm, out ok);
            box.Controls.Add(input); box.Controls.Add(label); box.Controls.Add(actions);
            return ShowModal(box) == DialogResult.OK && input.Text.Length > 0 ? input.Text : null;
        }
    }

    sealed class Grid {
        readonly TableLayoutPanel table;
        internal Grid(Form box) {
            table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(8), AutoScroll = true };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            box.Controls.Add(table);
        }
        internal T Add<T>(string label, T control) where T : Control {
            control.Dock = DockStyle.Fill;
            control.AccessibleName = label;
            table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Padding = new Padding(0, 6, 0, 0) });
            table.Controls.Add(control);
            return control;
        }
        internal CheckBox Check(string label, bool value) {
            var box = new CheckBox { Text = label, Checked = value, AutoSize = true, AccessibleName = label };
            table.Controls.Add(box);
            table.SetColumnSpan(box, 2);
            return box;
        }
        internal void Note(string text) {
            var label = new Label { Text = text, AutoSize = true, MaximumSize = new Size(520, 0), Padding = new Padding(0, 6, 0, 6) };
            table.Controls.Add(label);
            table.SetColumnSpan(label, 2);
        }
    }

    // Page ranges as typed by people (1-based); empty means every page.
    List<int> PagesFrom(string ranges) {
        if (ranges == null || ranges.Trim().Length == 0) return Enumerable.Range(0, pages).ToList();
        var parsed = ParseRanges(ranges, pages);
        if (parsed == null) return null;
        var result = new SortedSet<int>();
        foreach (var range in parsed) for (int i = range[0]; i <= range[1]; i++) result.Add(i);
        return result.ToList();
    }

    void InvalidPages() { MessageBox.Show(Text_("Enter pages such as 1-3, 5 within the document."), "MoDocs"); }

    // ---- Protection and cleaning (applied by every later save) --------------

    internal void SetSaveOptions(string password, string owner, bool compress, bool metadata, bool attachments, bool javascript) {
        saveOptions.Clear();
        if (!String.IsNullOrEmpty(password)) saveOptions["password"] = password;
        if (!String.IsNullOrEmpty(owner)) saveOptions["owner"] = owner;
        if (compress) saveOptions["compress"] = true;
        if (metadata) saveOptions["metadata"] = true;
        if (attachments) saveOptions["attachments"] = true;
        if (javascript) saveOptions["javascript"] = true;
    }

    object SaveRequest(string target, string digest) {
        var request = new Dictionary<string, object>(saveOptions);
        request["cmd"] = "save";
        request["path_out"] = target;
        request["expected_digest"] = digest;
        return request;
    }

    bool Option(string key) { return saveOptions.ContainsKey(key); }

    void ProtectDialog() {
        using (var box = Dialog("PdfProtect", Text_("Protect and clean…"), 560, 430)) {
            var grid = new Grid(box);
            grid.Note(Text_("These choices apply whenever you save this PDF. Leave the password empty for an unprotected copy."));
            var password = grid.Add(Text_("Password to open"), new TextBox { Name = "password", UseSystemPasswordChar = true, MaxLength = 127 });
            var confirm = grid.Add(Text_("Confirm password"), new TextBox { Name = "confirmPassword", UseSystemPasswordChar = true, MaxLength = 127 });
            var owner = grid.Add(Text_("Owner password (optional)"), new TextBox { Name = "owner", UseSystemPasswordChar = true, MaxLength = 127 });
            if (Option("password")) password.Text = confirm.Text = (string)saveOptions["password"];
            if (Option("owner")) owner.Text = (string)saveOptions["owner"];
            var compress = grid.Check(Text_("Compress the file"), Option("compress"));
            var metadata = grid.Check(Text_("Remove document properties and XMP metadata"), Option("metadata"));
            var attachments = grid.Check(Text_("Remove attached files"), Option("attachments"));
            var javascript = grid.Check(Text_("Remove JavaScript and automatic actions"), Option("javascript"));
            compress.Name = "compress"; metadata.Name = "metadata"; attachments.Name = "attachments"; javascript.Name = "javascript";
            Button ok;
            box.Controls.Add(Actions(box, Text_("Apply"), out ok));
            box.FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (box.DialogResult == DialogResult.OK && password.Text != confirm.Text) {
                    e.Cancel = true;
                    MessageBox.Show(Text_("The passwords do not match."), "MoDocs");
                }
            };
            if (ShowModal(box) != DialogResult.OK) return;
            SetSaveOptions(password.Text, owner.Text, compress.Checked, metadata.Checked, attachments.Checked, javascript.Checked);
            state.Text = Text_(password.Text.Length > 0 ? "Saved copies will be protected with AES-256." : "Saved copies will not be password protected.");
        }
    }

    // ---- Watermark and page numbers -----------------------------------------

    internal Task<bool> Watermark(List<int> targets, string text, int size, string color, double opacity, bool diagonal) {
        return Edit(new { cmd = "watermark", pages = targets, text, size, color, opacity, diagonal }, page);
    }

    internal Task<bool> NumberPages(List<int> targets, string style, string digits, string position, int start, int size) {
        return Edit(new { cmd = "number", pages = targets, style, digits, position, start, size }, page);
    }

    static readonly string[] Colors = { "#C0392B", "#5D6D7E", "#1F618D", "#1E8449" };

    async Task WatermarkDialog() {
        List<int> targets; string text; int size; string color; double opacity; bool diagonal;
        using (var box = Dialog("PdfWatermark", Text_("Watermark…"), 520, 400)) {
            var grid = new Grid(box);
            var words = grid.Add(Text_("Text"), new TextBox { Name = "text", MaxLength = 200, Text = Text_("Confidential") });
            var points = grid.Add(Text_("Size"), new NumericUpDown { Name = "size", Minimum = 8, Maximum = 160, Value = 48 });
            var shade = grid.Add(Text_("Color"), new ComboBox { Name = "color", DropDownStyle = ComboBoxStyle.DropDownList });
            shade.Items.AddRange(new object[] { Text_("Red"), Text_("Gray"), Text_("Blue"), Text_("Green") });
            shade.SelectedIndex = 0;
            var alpha = grid.Add(Text_("Opacity (%)"), new NumericUpDown { Name = "opacity", Minimum = 5, Maximum = 100, Value = 25 });
            var slanted = grid.Check(Text_("Diagonal"), true);
            var ranges = grid.Add(Text_("Pages (empty for all)"), new TextBox { Name = "pages" });
            Button ok;
            box.Controls.Add(Actions(box, Text_("Apply"), out ok));
            if (ShowModal(box) != DialogResult.OK || words.Text.Trim().Length == 0) return;
            targets = PagesFrom(ranges.Text);
            text = words.Text.Trim(); size = (int)points.Value; color = Colors[shade.SelectedIndex];
            opacity = (double)alpha.Value / 100.0; diagonal = slanted.Checked;
        }
        if (targets == null) { InvalidPages(); return; }
        if (await Watermark(targets, text, size, color, opacity, diagonal)) state.Text = Text_("Watermark added.");
    }

    static readonly string[] Styles = { "n", "n-of", "dash", "page-n", "page-n-ar", "page-n-of-ar" };
    static readonly string[] Positions = { "bottom-center", "bottom-left", "bottom-right", "top-center", "top-left", "top-right" };

    async Task NumbersDialog() {
        List<int> targets; string style, digits, position; int start, size;
        using (var box = Dialog("PdfNumbers", Text_("Page numbers…"), 520, 400)) {
            var grid = new Grid(box);
            var format = grid.Add(Text_("Format"), new ComboBox { Name = "format", DropDownStyle = ComboBoxStyle.DropDownList });
            format.Items.AddRange(new object[] { "1", "1 / N", "- 1 -", "Page 1", "صفحة 1", "صفحة 1 من N" });
            format.SelectedIndex = arabic ? 5 : 1;
            var numerals = grid.Add(Text_("Digits"), new ComboBox { Name = "digits", DropDownStyle = ComboBoxStyle.DropDownList });
            numerals.Items.AddRange(new object[] { "1 2 3", "١ ٢ ٣" });
            numerals.SelectedIndex = arabic ? 1 : 0;
            var place = grid.Add(Text_("Position"), new ComboBox { Name = "position", DropDownStyle = ComboBoxStyle.DropDownList });
            place.Items.AddRange(new object[] { Text_("Bottom center"), Text_("Bottom left"), Text_("Bottom right"),
                Text_("Top center"), Text_("Top left"), Text_("Top right") });
            place.SelectedIndex = 0;
            var first = grid.Add(Text_("First number"), new NumericUpDown { Name = "start", Minimum = 0, Maximum = 99999, Value = 1 });
            var points = grid.Add(Text_("Size"), new NumericUpDown { Name = "size", Minimum = 6, Maximum = 48, Value = 11 });
            var ranges = grid.Add(Text_("Pages (empty for all)"), new TextBox { Name = "pages" });
            Button ok;
            box.Controls.Add(Actions(box, Text_("Apply"), out ok));
            if (ShowModal(box) != DialogResult.OK) return;
            targets = PagesFrom(ranges.Text);
            style = Styles[format.SelectedIndex]; digits = numerals.SelectedIndex == 1 ? "arabic" : "latin";
            position = Positions[place.SelectedIndex]; start = (int)first.Value; size = (int)points.Value;
        }
        if (targets == null) { InvalidPages(); return; }
        if (await NumberPages(targets, style, digits, position, start, size)) state.Text = Text_("Page numbers added.");
    }

    // ---- True redaction -----------------------------------------------------

    internal Task<bool> RedactSelection() {
        if (selectionEnd <= selectionStart) {
            state.Text = Text_("Select text to redact first.");
            return Task.FromResult(false);
        }
        return Redacted(Edit(new { cmd = "redact", page, start = selectionStart, end = selectionEnd }, page));
    }

    // Box in rendered-bitmap pixels; the worker maps it through the rotation.
    internal Task<bool> RedactBox(Rectangle box) {
        return Redacted(Edit(new { cmd = "redact", page, width = renderedWidth, height = renderedHeight,
            boxes = new[] { new[] { box.Left, box.Top, box.Right, box.Bottom } } }, page));
    }

    internal Task<bool> RedactEverywhere(string query) { return Redacted(Edit(new { cmd = "redact_text", query }, page)); }

    internal Task<bool> RedactMatches(IEnumerable<Dictionary<string, object>> found) {
        var matches = found.Select(m => new { page = Convert.ToInt32(m["page"]), start = Convert.ToInt32(m["start"]), end = Convert.ToInt32(m["end"]) }).ToList();
        return Redacted(Edit(new { cmd = "redact_text", matches }, page));
    }

    async Task<bool> Redacted(Task<bool> edit) {
        bool done = await edit;
        if (done) state.Text = Text_("Redacted. The content is removed from saved copies; Undo is available until you close.");
        else if (LastEditError != null && LastEditError.Contains("Nothing to redact")) state.Text = Text_("Nothing to redact there.");
        return done;
    }

    internal async Task<int> CountMatches(string query) {
        var reply = await worker.Call(new { cmd = "find_all", query });
        return Convert.ToInt32(reply["matches"]);
    }

    async Task RedactWordsDialog() {
        string needle = Ask("PdfRedactText", Text_("Redact every match…"), Text_("Text to remove from every page"), Text_("Find"), query.Text, false, 256);
        if (needle == null || editing || rendering) return;
        int count;
        try { count = await CountMatches(needle); }
        catch (IOException) { state.Text = Text_("Could not search this PDF."); return; }
        if (count == 0) { state.Text = Text_("No matches found."); return; }
        if (MessageBox.Show(String.Format(Text_("Redact {0} matches? The text and anything under it will be removed from saved copies."), count),
                "MoDocs", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
            await RedactEverywhere(needle);
    }

    // ---- Area gestures (redaction box, handwritten signature placement) -----

    void ToggleArea(AreaMode mode) {
        if (areaMode == mode) { EndAreaMode(); return; }
        EndNotePlacement();
        areaMode = mode;
        picture.Cursor = Cursors.Cross;
        state.Text = Text_(mode == AreaMode.Redact ? "Drag over the area to redact." : "Drag where the signature should appear.");
        UpdateEditState();
    }

    void EndAreaMode() {
        if (areaMode == AreaMode.None && !areaDragging) return;
        areaMode = AreaMode.None; areaDragging = false; areaBox = Rectangle.Empty;
        picture.Capture = false; picture.Cursor = Cursors.IBeam; picture.Invalidate();
        if (pendingInk != null) { pendingInk.Dispose(); pendingInk = null; }
        UpdateEditState();
    }

    bool BeginAreaDrag(Point location) {
        if (areaMode == AreaMode.None) return false;
        areaStart = location; areaBox = new Rectangle(location, Size.Empty);
        areaDragging = true; picture.Capture = true;
        return true;
    }

    bool MoveAreaDrag(Point location) {
        if (!areaDragging) return false;
        areaBox = Rectangle.FromLTRB(Math.Min(areaStart.X, location.X), Math.Min(areaStart.Y, location.Y),
                                     Math.Max(areaStart.X, location.X), Math.Max(areaStart.Y, location.Y));
        picture.Invalidate();
        return true;
    }

    async Task<bool> EndAreaDrag(Point location) {
        if (!areaDragging) return false;
        MoveAreaDrag(location);
        areaDragging = false; picture.Capture = false;
        var mode = areaMode;
        var a = ToPixels(areaBox.Location);
        var b = ToPixels(new Point(areaBox.Right, areaBox.Bottom));
        var pixels = Rectangle.FromLTRB(Math.Max(0, a.X), Math.Max(0, a.Y), Math.Min(renderedWidth, b.X), Math.Min(renderedHeight, b.Y));
        if (pixels.Width < 6 || pixels.Height < 6) { areaBox = Rectangle.Empty; picture.Invalidate(); return true; }
        Bitmap ink = pendingInk; pendingInk = null;
        EndAreaMode();
        try {
            if (mode == AreaMode.Redact) await RedactBox(pixels);
            else if (mode == AreaMode.Handwriting && ink != null) await StampInk(ink, pixels);
        } finally { if (ink != null) ink.Dispose(); }
        return true;
    }

    void PaintArea(object sender, PaintEventArgs e) {
        if (areaBox.Width <= 0 || areaBox.Height <= 0) return;
        using (var fill = new SolidBrush(Color.FromArgb(areaMode == AreaMode.Redact ? 120 : 40, areaMode == AreaMode.Redact ? Color.Black : Color.RoyalBlue)))
        using (var edge = new Pen(Color.FromArgb(220, 30, 30, 30), 1) { DashStyle = DashStyle.Dash }) {
            e.Graphics.FillRectangle(fill, areaBox);
            e.Graphics.DrawRectangle(edge, areaBox);
        }
    }

    // ---- Mo Privacy Shield --------------------------------------------------

    internal Task<Dictionary<string, object>> ScanPrivacy() { return worker.Call(new { cmd = "privacy" }); }
    internal Task<bool> RemoveComments() { return Edit(new { cmd = "remove_comments" }, page); }

    static readonly Dictionary<string, string> Kinds = new Dictionary<string, string> {
        { "email", "Email address" }, { "phone", "Phone number" }, { "national-id", "National ID number" },
        { "card", "Payment card number" }, { "iban", "IBAN" } };

    async Task PrivacyDialog() {
        if (editing || rendering) return;
        Dictionary<string, object> report;
        try { report = await ScanPrivacy(); }
        catch (IOException) { state.Text = Text_("Could not scan this PDF."); return; }
        var hidden = (Dictionary<string, object>)report["hidden"];
        var info = (Dictionary<string, object>)hidden["info"];
        var found = ((IEnumerable)report["sensitive"]).Cast<Dictionary<string, object>>().ToList();
        int comments = Convert.ToInt32(report["comments"]);
        string action = null;
        List<Dictionary<string, object>> chosen = null;
        using (var box = Dialog("PdfPrivacy", Text_("Mo Privacy Shield…"), 640, 520)) {
            var lines = new List<string>();
            lines.Add(String.Format(Text_("Document properties: {0}"), info.Count == 0 ? Text_("none") : String.Join(", ", info.Keys)));
            lines.Add(String.Format(Text_("XMP metadata: {0}"), Text_(Convert.ToBoolean(hidden["xmp"]) ? "present" : "none")));
            lines.Add(String.Format(Text_("Attached files: {0}"), Convert.ToInt32(hidden["attachments"])));
            lines.Add(String.Format(Text_("JavaScript or automatic actions: {0}"), Text_(Convert.ToBoolean(hidden["javascript"]) ? "present" : "none")));
            lines.Add(String.Format(Text_("Layers: {0}"), Text_(Convert.ToBoolean(hidden["layers"]) ? "present" : "none")));
            lines.Add(String.Format(Text_("Comments and notes: {0}"), comments));
            lines.Add(String.Format(Text_("Sensitive text found: {0}"), found.Count));
            var summary = new Label { Name = "summary", Text = String.Join(Environment.NewLine, lines), Dock = DockStyle.Top, AutoSize = true,
                Padding = new Padding(8), MaximumSize = new Size(600, 0) };
            var list = new ListView { Name = "sensitive", Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true,
                AccessibleName = Text_("Sensitive text found"), RightToLeftLayout = arabic };
            list.Columns.Add(Text_("Page"), 70); list.Columns.Add(Text_("Kind"), 220); list.Columns.Add(Text_("Sample"), 260);
            foreach (var item in found) {
                string kind; if (!Kinds.TryGetValue((string)item["kind"], out kind)) kind = (string)item["kind"];
                list.Items.Add(new ListViewItem(new[] { (Convert.ToInt32(item["page"]) + 1).ToString(), Text_(kind), (string)item["sample"] }) { Checked = true, Tag = item });
            }
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
            Func<string, string, bool, Button> add = delegate(string name, string label, bool enabled) {
                var button = new Button { Name = name, Text = label, AutoSize = true, Enabled = enabled && Editable };
                button.Click += delegate { action = name; box.DialogResult = DialogResult.OK; };
                actions.Controls.Add(button);
                return button;
            };
            add("redact", Text_("Redact checked items"), found.Count > 0);
            add("comments", Text_("Remove comments"), comments > 0);
            add("clean", Text_("Remove hidden data when saving"), true);
            var close = new Button { Name = "cancel", Text = Text_("Close"), DialogResult = DialogResult.Cancel, AutoSize = true };
            actions.Controls.Add(close); box.CancelButton = close;
            box.Controls.Add(list); box.Controls.Add(summary); box.Controls.Add(actions);
            if (ShowModal(box) != DialogResult.OK) return;
            chosen = list.CheckedItems.Cast<ListViewItem>().Select(i => (Dictionary<string, object>)i.Tag).ToList();
        }
        if (action == "redact" && chosen.Count > 0) await RedactMatches(chosen);
        else if (action == "comments") { if (await RemoveComments()) state.Text = Text_("Comments removed."); }
        else if (action == "clean") {
            saveOptions["metadata"] = true; saveOptions["attachments"] = true; saveOptions["javascript"] = true;
            state.Text = Text_("Hidden data will be removed from saved copies.");
        }
    }

    // ---- Forms --------------------------------------------------------------

    internal async Task<List<Dictionary<string, object>>> Fields() {
        var reply = await worker.Call(new { cmd = "fields" });
        return ((IEnumerable)reply["fields"]).Cast<Dictionary<string, object>>().ToList();
    }

    internal Task<bool> SetField(int fieldPage, int slot, object value) {
        return Edit(new { cmd = "set_field", page = fieldPage, slot, value }, fieldPage);
    }

    static readonly Dictionary<string, string> FieldKinds = new Dictionary<string, string> {
        { "text", "Text" }, { "checkbox", "Check box" }, { "radio", "Option button" }, { "combo", "Choice list" },
        { "list", "Choice list" }, { "button", "Button" }, { "signature", "Signature field" }, { "other", "Other" } };

    async Task FormDialog() {
        if (editing || rendering) return;
        List<Dictionary<string, object>> found;
        try { found = await Fields(); }
        catch (IOException) { state.Text = Text_("Could not read the form."); return; }
        if (found.Count == 0) { MessageBox.Show(Text_("This PDF has no fillable fields."), "MoDocs"); return; }
        using (var box = Dialog("PdfForm", Text_("Fill form…"), 640, 520)) {
            var list = new ListView { Name = "fields", Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false,
                HideSelection = false, AccessibleName = Text_("Fill form…"), RightToLeftLayout = arabic };
            list.Columns.Add(Text_("Page"), 60); list.Columns.Add(Text_("Field"), 200); list.Columns.Add(Text_("Kind"), 120); list.Columns.Add(Text_("Value"), 220);
            var editor = new Panel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(8) };
            var textValue = new TextBox { Name = "value", Dock = DockStyle.Fill, MaxLength = 4000, Visible = false, AccessibleName = Text_("Value") };
            var checkValue = new CheckBox { Name = "checked", Dock = DockStyle.Fill, Text = Text_("Checked"), Visible = false };
            var choiceValue = new ComboBox { Name = "choice", Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Visible = false, AccessibleName = Text_("Value") };
            var apply = new Button { Name = "apply", Text = Text_("Apply"), Dock = DockStyle.Right, AutoSize = true, Enabled = false };
            editor.Controls.Add(textValue); editor.Controls.Add(checkValue); editor.Controls.Add(choiceValue); editor.Controls.Add(apply);
            var status = new Label { Name = "status", Dock = DockStyle.Bottom, Height = 24, Padding = new Padding(8, 4, 8, 0) };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
            var close = new Button { Name = "cancel", Text = Text_("Close"), DialogResult = DialogResult.Cancel, AutoSize = true };
            actions.Controls.Add(close); box.CancelButton = close;
            Action fill = delegate {
                list.Items.Clear();
                foreach (var field in found) {
                    string kind; if (!FieldKinds.TryGetValue((string)field["kind"], out kind)) kind = "Other";
                    string value = field.ContainsKey("checked") ? Text_(Convert.ToBoolean(field["checked"]) ? "Checked" : "Not checked") : (string)field["value"];
                    list.Items.Add(new ListViewItem(new[] { (Convert.ToInt32(field["page"]) + 1).ToString(), (string)field["name"], Text_(kind), value }) { Tag = field });
                }
            };
            fill();
            Func<Dictionary<string, object>> current = delegate {
                return list.SelectedItems.Count == 1 ? (Dictionary<string, object>)list.SelectedItems[0].Tag : null;
            };
            list.SelectedIndexChanged += delegate {
                var field = current();
                string kind = field == null ? "" : (string)field["kind"];
                bool locked = field == null || Convert.ToBoolean(field["readonly"]);
                textValue.Visible = kind == "text"; checkValue.Visible = kind == "checkbox" || kind == "radio";
                choiceValue.Visible = kind == "combo" || kind == "list";
                if (textValue.Visible) textValue.Text = (string)field["value"];
                if (checkValue.Visible) checkValue.Checked = Convert.ToBoolean(field["checked"]);
                if (choiceValue.Visible) {
                    choiceValue.Items.Clear();
                    var options = ((IEnumerable)field["options"]).Cast<string>().ToList();
                    choiceValue.Items.AddRange(options.Cast<object>().ToArray());
                    choiceValue.SelectedIndex = options.IndexOf((string)field["value"]);
                }
                apply.Enabled = !locked && (textValue.Visible || checkValue.Visible || choiceValue.Visible);
                status.Text = field != null && locked ? Text_("This field is read-only.") : "";
            };
            apply.Click += async delegate {
                var field = current();
                if (field == null) return;
                object value = textValue.Visible ? (object)textValue.Text : checkValue.Visible ? (object)checkValue.Checked : (object)choiceValue.SelectedIndex;
                if (choiceValue.Visible && choiceValue.SelectedIndex < 0) return;
                apply.Enabled = false;
                bool ok = await SetField(Convert.ToInt32(field["page"]), Convert.ToInt32(field["slot"]), value);
                status.Text = Text_(ok ? "Field updated." : "Could not update this field.");
                if (ok) { try { found = await Fields(); fill(); } catch (IOException) { } }
            };
            box.Controls.Add(list); box.Controls.Add(editor); box.Controls.Add(status); box.Controls.Add(actions);
            ShowModal(box);
        }
    }

    // ---- Handwritten signature (an image, not a digital signature) ----------

    void HandwritingDialog() {
        var ink = DrawSignature();
        if (ink == null) return;
        if (pendingInk != null) pendingInk.Dispose();
        ToggleArea(AreaMode.Handwriting);
        pendingInk = ink;
    }

    Bitmap DrawSignature() {
        using (var box = Dialog("PdfHandwriting", Text_("Handwritten signature…"), 640, 380)) {
            var surface = new Bitmap(600, 200, PixelFormat.Format32bppArgb);
            var pad = new PictureBox { Name = "pad", Dock = DockStyle.Fill, BackColor = Color.White, Image = surface,
                SizeMode = PictureBoxSizeMode.CenterImage, Cursor = Cursors.Cross, AccessibleName = Text_("Signature pad") };
            var note = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(600, 0), Padding = new Padding(8),
                Text = Text_("Sign with the mouse, pen or finger. This places an image of your signature; it is not a digital signature and does not protect the document from changes.") };
            bool drawn = false; Point? last = null;
            Func<Point, Point> toImage = delegate(Point p) {
                return new Point(p.X - (pad.ClientSize.Width - surface.Width) / 2, p.Y - (pad.ClientSize.Height - surface.Height) / 2);
            };
            pad.MouseDown += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) last = toImage(e.Location); };
            pad.MouseUp += delegate { last = null; };
            pad.MouseMove += delegate(object sender, MouseEventArgs e) {
                if (last == null || e.Button != MouseButtons.Left) return;
                var next = toImage(e.Location);
                using (var g = Graphics.FromImage(surface))
                using (var pen = new Pen(Color.FromArgb(255, 18, 38, 92), 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawLine(pen, last.Value, next);
                }
                last = next; drawn = true; pad.Invalidate();
            };
            Button ok;
            var actions = Actions(box, Text_("Place signature"), out ok);
            var clear = new Button { Name = "clear", Text = Text_("Clear"), AutoSize = true };
            clear.Click += delegate {
                using (var g = Graphics.FromImage(surface)) g.Clear(Color.Transparent);
                drawn = false; pad.Invalidate();
            };
            actions.Controls.Add(clear);
            box.AcceptButton = null;
            box.Controls.Add(pad); box.Controls.Add(note); box.Controls.Add(actions);
            bool placed = ShowModal(box) == DialogResult.OK && drawn;
            pad.Image = null;
            if (!placed) { surface.Dispose(); return null; }
            return surface;
        }
    }

    // Crop to the ink, keep its proportions inside the dragged box and send
    // straight (non-premultiplied) BGRA rows to the worker.
    internal async Task<bool> StampInk(Bitmap ink, Rectangle pixels) {
        Rectangle used = InkBounds(ink);
        if (used.IsEmpty) return false;
        double scale = Math.Min(pixels.Width / (double)used.Width, pixels.Height / (double)used.Height);
        int width = Math.Max(1, (int)(used.Width * scale)), height = Math.Max(1, (int)(used.Height * scale));
        var placed = new Rectangle(pixels.Left + (pixels.Width - width) / 2, pixels.Top + (pixels.Height - height) / 2, width, height);
        using (var cropped = ink.Clone(used, PixelFormat.Format32bppArgb)) {
            var data = cropped.LockBits(new Rectangle(Point.Empty, cropped.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] raw;
            try {
                raw = new byte[14 + used.Width * used.Height * 4];
                System.Text.Encoding.ASCII.GetBytes("MOIMG1").CopyTo(raw, 0);
                BitConverter.GetBytes(used.Width).CopyTo(raw, 6);
                BitConverter.GetBytes(used.Height).CopyTo(raw, 10);
                for (int y = 0; y < used.Height; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), raw, 14 + y * used.Width * 4, used.Width * 4);
            } finally { cropped.UnlockBits(data); }
            await Task.Run(delegate { File.WriteAllBytes(Path.Combine(worker.Session, "stamp.raw"), raw); });
        }
        bool done = await Edit(new { cmd = "stamp_image", page, width = renderedWidth, height = renderedHeight,
            left = placed.Left, right = placed.Right, top = placed.Top, bottom = placed.Bottom }, page);
        if (done) state.Text = Text_("Signature image placed.");
        return done;
    }

    static Rectangle InkBounds(Bitmap ink) {
        int left = ink.Width, top = ink.Height, right = -1, bottom = -1;
        var data = ink.LockBits(new Rectangle(Point.Empty, ink.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try {
            var row = new byte[ink.Width * 4];
            for (int y = 0; y < ink.Height; y++) {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < ink.Width; x++)
                    if (row[x * 4 + 3] > 8) {
                        if (x < left) left = x; if (x > right) right = x;
                        if (y < top) top = y; if (y > bottom) bottom = y;
                    }
            }
        } finally { ink.UnlockBits(data); }
        if (right < 0) return Rectangle.Empty;
        left = Math.Max(0, left - 4); top = Math.Max(0, top - 4);
        right = Math.Min(ink.Width - 1, right + 4); bottom = Math.Min(ink.Height - 1, bottom + 4);
        return Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    // ---- Digital signature (certificate from the Windows store) -------------

    const int SignatureCapacity = 16384;

    internal static X509Certificate2Collection SigningCertificates() {
        var result = new X509Certificate2Collection();
        var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        try {
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            foreach (var cert in store.Certificates.Find(X509FindType.FindByTimeValid, DateTime.Now, false)) {
                if (!cert.HasPrivateKey) continue;
                var usage = cert.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
                if (usage != null && (usage.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) == 0) continue;
                result.Add(cert);
            }
        } catch (CryptographicException) { }
        finally { store.Close(); }
        return result;
    }

    static byte[] SignCms(byte[] content, X509Certificate2 certificate) {
        var cms = new SignedCms(new ContentInfo(content), true);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, certificate) {
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.WholeChain };
        signer.SignedAttributes.Add(new Pkcs9SigningTime(DateTime.UtcNow));
        cms.ComputeSignature(signer, false);
        return cms.Encode();
    }

    // Sign the current document state into a new file. The signature covers
    // the whole saved copy; any later change to that copy invalidates it.
    internal async Task<bool> SignDigitally(X509Certificate2 certificate, string target, string reason) {
        if (editing || rendering || stopping) return false;
        editing = true;
        if (tab != null) { tab.Busy = true; refresh(); }
        UpdateEditState();
        try {
            var prepared = await worker.Call(new { cmd = "sign_prepare", page, px = 0, py = 0,
                width = Math.Max(1, renderedWidth), height = Math.Max(1, renderedHeight), reason = reason ?? "" });
            byte[] content = File.ReadAllBytes(Path.Combine(worker.Session, "signed-content.bin"));
            // On the UI thread: smart cards and protected keys may ask for a PIN.
            byte[] der = SignCms(content, certificate);
            if (der.Length > SignatureCapacity) throw new IOException("SignatureTooLarge");
            File.WriteAllBytes(Path.Combine(worker.Session, "signature.der"), der);
            await worker.Call(new { cmd = "sign_publish", start = prepared["start"], end = prepared["end"], path_out = target });
            state.Text = String.Format(Text_("Digitally signed copy saved: {0}"), Path.GetFileName(target));
            return true;
        } catch (CryptographicException) {
            if (!stopping) state.Text = Text_("The certificate could not sign. Check that its private key is available.");
            return false;
        } catch (Exception) {
            if (!stopping) state.Text = Text_("Could not sign this PDF.");
            return false;
        } finally {
            editing = false;
            if (tab != null && !IsDisposed) { tab.Busy = false; refresh(); }
            if (!IsDisposed) UpdateEditState();
        }
    }

    async Task DigitalSignDialog() {
        EndAreaMode();
        var available = SigningCertificates();
        if (available.Count == 0) {
            MessageBox.Show(Text_("No personal certificate with a private key was found in Windows. A digital signature needs a certificate from your organization or a certificate authority. You can still add a handwritten signature image."),
                "MoDocs", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var picked = X509Certificate2UI.SelectFromCollection(available, Text_("Digital signature…"),
            Text_("Choose the certificate to sign with. The signed copy proves who signed it and shows any later change."),
            X509SelectionFlag.SingleSelection, Handle);
        if (picked.Count != 1) return;
        if (saveOptions.ContainsKey("password") && MessageBox.Show(
                Text_("The digitally signed copy will not be password protected. Continue?"), "MoDocs",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        string target = ChoosePdf(BaseName + Text_(" - signed") + ".pdf");
        if (target == null) return;
        await SignDigitally(picked[0], target, "");
    }

    // ---- Verification -------------------------------------------------------

    internal async Task<List<SignatureCheck>> VerifySignatures() {
        var reply = await worker.Call(new { cmd = "signatures" });
        var found = ((IEnumerable)reply["signatures"]).Cast<Dictionary<string, object>>().ToList();
        var result = new List<SignatureCheck>();
        if (found.Count == 0) return result;
        byte[] file = await Task.Run(() => File.ReadAllBytes(Snapshot));
        for (int slot = 0; slot < found.Count; slot++) {
            var sig = found[slot];
            var check = new SignatureCheck { Time = (string)sig["time"], Reason = (string)sig["reason"], SubFilter = (string)sig["subfilter"], Signer = "" };
            check.Supported = check.SubFilter == "adbe.pkcs7.detached" || check.SubFilter == "ETSI.CAdES.detached";
            result.Add(check);
            var ranges = ((IEnumerable)sig["ranges"]).Cast<object>().Select(r => Convert.ToInt64(r)).ToArray();
            if (!check.Supported || ranges.Length != 4 || ranges.Any(r => r < 0) || ranges[0] + ranges[1] > ranges[2] || ranges[2] + ranges[3] > file.Length) continue;
            check.WholeFile = ranges[0] == 0 && ranges[2] + ranges[3] == file.Length;
            var content = new byte[ranges[1] + ranges[3]];
            Buffer.BlockCopy(file, (int)ranges[0], content, 0, (int)ranges[1]);
            Buffer.BlockCopy(file, (int)ranges[2], content, (int)ranges[1], (int)ranges[3]);
            try {
                var cms = new SignedCms(new ContentInfo(content), true);
                cms.Decode(File.ReadAllBytes(Path.Combine(worker.Session, "signature-" + slot + ".der")));
                var info = cms.SignerInfos[0];
                if (info.Certificate != null) check.Signer = info.Certificate.GetNameInfo(X509NameType.SimpleName, false);
                cms.CheckSignature(true);
                check.Intact = true;
                if (info.Certificate != null) {
                    using (var chain = new X509Chain()) {
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        chain.ChainPolicy.ExtraStore.AddRange(cms.Certificates);
                        foreach (var attribute in info.SignedAttributes)
                            foreach (var value in attribute.Values)
                                if (value is Pkcs9SigningTime) chain.ChainPolicy.VerificationTime = ((Pkcs9SigningTime)value).SigningTime.ToLocalTime();
                        check.Trusted = chain.Build(info.Certificate);
                    }
                }
            } catch (CryptographicException) { check.Intact = false; }
        }
        return result;
    }

    async Task VerifyDialog() {
        if (editing || rendering) return;
        List<SignatureCheck> checks;
        try { checks = await VerifySignatures(); }
        catch (Exception) { state.Text = Text_("Could not read the signatures."); return; }
        if (checks.Count == 0) {
            MessageBox.Show(Text_("This PDF has no digital signatures. A handwritten signature image cannot be verified."), "MoDocs");
            return;
        }
        using (var box = Dialog("PdfSignatures", Text_("Verify signatures…"), 720, 360)) {
            var list = new ListView { Name = "signatures", Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
                AccessibleName = Text_("Verify signatures…"), RightToLeftLayout = arabic };
            list.Columns.Add(Text_("Signer"), 170); list.Columns.Add(Text_("Signed at"), 140);
            list.Columns.Add(Text_("Content"), 150); list.Columns.Add(Text_("Certificate"), 130); list.Columns.Add(Text_("Coverage"), 120);
            foreach (var check in checks)
                list.Items.Add(new ListViewItem(new[] {
                    check.Signer.Length > 0 ? check.Signer : Text_("Unknown"),
                    check.Time,
                    Text_(!check.Supported ? "Unsupported type" : check.Intact ? "Unchanged since signing" : "Changed or damaged"),
                    Text_(check.Trusted ? "Trusted" : "Not trusted on this PC"),
                    Text_(check.WholeFile ? "Whole file" : "Later changes added") }));
            var note = new Label { Dock = DockStyle.Bottom, AutoSize = true, MaximumSize = new Size(680, 0), Padding = new Padding(8),
                Text = Text_("Checked offline. Revocation is not checked without an internet connection.") };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
            var close = new Button { Name = "cancel", Text = Text_("Close"), DialogResult = DialogResult.Cancel, AutoSize = true };
            actions.Controls.Add(close); box.CancelButton = close;
            box.Controls.Add(list); box.Controls.Add(note); box.Controls.Add(actions);
            ShowModal(box);
        }
    }

    // ---- Mo Smart Compare and text export -----------------------------------

    internal Task<Dictionary<string, object>> CompareWith(string other) { return worker.Call(new { cmd = "compare", other }); }
    internal Task<bool> ExportText(string target) { return Export(new { cmd = "export_text", path_out = target }); }

    async Task CompareDialog() {
        if (editing || rendering) return;
        string other;
        using (var dialog = new OpenFileDialog { Filter = "PDF|*.pdf", Title = Text_("Mo Smart Compare…") }) {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            other = dialog.FileName;
        }
        Dictionary<string, object> result;
        state.Text = Text_("Comparing…");
        try { result = await CompareWith(other); }
        catch (IOException) { state.Text = Text_("Could not compare. The other PDF may be damaged or protected."); return; }
        var pagesFound = ((IEnumerable)result["pages"]).Cast<Dictionary<string, object>>().ToList();
        var changes = ((IEnumerable)result["changes"]).Cast<Dictionary<string, object>>().ToList();
        int differing = pagesFound.Count(p => (string)p["status"] != "same");
        state.Text = String.Format(Text_("{0} of {1} pages differ"), differing, pagesFound.Count);
        using (var box = Dialog("PdfCompare", Text_("Mo Smart Compare…"), 820, 560)) {
            var summary = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8),
                Text = String.Format(Text_("{0} of {1} pages differ"), differing, pagesFound.Count) + "   ·   " +
                       Path.GetFileName(path) + "  ↔  " + Path.GetFileName(other) };
            var pageList = new ListView { Name = "pages", Dock = DockStyle.Top, Height = 170, View = View.Details, FullRowSelect = true,
                AccessibleName = Text_("Pages"), RightToLeftLayout = arabic };
            pageList.Columns.Add(Text_("Page"), 70); pageList.Columns.Add(Text_("Status"), 140);
            pageList.Columns.Add(Text_("Text changes"), 120); pageList.Columns.Add(Text_("Visual difference"), 140);
            foreach (var p in pagesFound) {
                string status = (string)p["status"];
                pageList.Items.Add(new ListViewItem(new[] { (Convert.ToInt32(p["page"]) + 1).ToString(),
                    Text_(status == "same" ? "Same" : status == "added" ? "Only in the other file" : status == "removed" ? "Only in this file" : "Changed"),
                    p.ContainsKey("text_changes") ? Convert.ToString(p["text_changes"]) : "—",
                    Math.Round(Convert.ToDouble(p["visual"]) * 100, 1) + "%" }));
            }
            var changeList = new ListView { Name = "changes", Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
                AccessibleName = Text_("Text changes"), RightToLeftLayout = arabic };
            changeList.Columns.Add(Text_("Page"), 60); changeList.Columns.Add(Text_("Change"), 100);
            changeList.Columns.Add(Text_("This file"), 300); changeList.Columns.Add(Text_("Other file"), 300);
            foreach (var c in changes) {
                string kind = (string)c["kind"];
                changeList.Items.Add(new ListViewItem(new[] { (Convert.ToInt32(c["page"]) + 1).ToString(),
                    Text_(kind == "insert" ? "Added" : kind == "delete" ? "Removed" : "Replaced"), (string)c["before"], (string)c["after"] }));
            }
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
            var close = new Button { Name = "cancel", Text = Text_("Close"), DialogResult = DialogResult.Cancel, AutoSize = true };
            actions.Controls.Add(close); box.CancelButton = close;
            box.Controls.Add(changeList); box.Controls.Add(pageList); box.Controls.Add(summary); box.Controls.Add(actions);
            ShowModal(box);
        }
    }

    async Task ExportTextDialog() {
        if (editing || rendering) return;
        using (var dialog = new SaveFileDialog { Filter = Text_("Text") + "|*.txt", DefaultExt = "txt", AddExtension = true,
            Title = Text_("Export text…"), FileName = BaseName + ".txt", OverwritePrompt = false }) {
            dialog.FileOk += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                if (File.Exists(dialog.FileName)) { e.Cancel = true; MessageBox.Show(Text_("Choose an unused name to protect the existing file."), "MoDocs"); }
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            if (await ExportText(dialog.FileName)) state.Text = Text_("Text exported.");
        }
    }
}
