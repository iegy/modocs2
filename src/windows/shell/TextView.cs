using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

// RichEdit 4.1+ (msftedit.dll) shapes Arabic and mixes directions better
// than the RichEdit 3 that WinForms loads by default. Paste is always plain.
internal sealed class MoRichText : RichTextBox
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string name);
    static readonly bool modern = LoadLibrary("msftedit.dll") != IntPtr.Zero;

    // True while the window is being created: the text streamed in then
    // raises TextChanged, which is not an edit.
    internal bool Creating { get; private set; }

    protected override void OnHandleCreated(EventArgs e) {
        Creating = true;
        try { base.OnHandleCreated(e); }
        finally { Creating = false; }
    }

    protected override CreateParams CreateParams {
        get {
            var parameters = base.CreateParams;
            if (modern) parameters.ClassName = "RICHEDIT50W";
            return parameters;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
        if (keyData == (Keys.Control | Keys.V) || keyData == (Keys.Shift | Keys.Insert)) {
            if (!ReadOnly && Clipboard.ContainsText()) SelectedText = Clipboard.GetText().Replace("\r\n", "\n");
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}

// Text Object Model: lets highlighting change colors without entering the
// undo history and without repainting on every token.
[ComImport, Guid("8CC497C0-A1DF-11CE-8098-00AA0047BE5D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITextDocument
{
    string Name { get; }
    [return: MarshalAs(UnmanagedType.IDispatch)] object GetSelection();
    int StoryCount { get; }
    [return: MarshalAs(UnmanagedType.IDispatch)] object GetStoryRanges();
    int Saved { get; set; }
    float DefaultTabStop { get; set; }
    void New();
    void Open(ref object file, int flags, int codePage);
    void Save(ref object file, int flags, int codePage);
    int Freeze();
    int Unfreeze();
    void BeginEditCollection();
    void EndEditCollection();
    int Undo(int count);
    int Redo(int count);
}

internal sealed class TextView : Panel
{
    const int EM_GETOLEINTERFACE = 0x400 + 60, EM_EMPTYUNDOBUFFER = 0xCD, EM_GETSCROLLPOS = 0x400 + 221, EM_SETSCROLLPOS = 0x400 + 222;
    const int tomSuspend = -9999995, tomResume = -9999994;
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, out IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, ref Point lParam);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    readonly DocumentTab tab;
    readonly Shell workspace;
    readonly Action refresh;
    internal readonly MoRichText Editor = new MoRichText {
        Name = "textEditor", Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, AcceptsTab = true, DetectUrls = false,
        HideSelection = false, WordWrap = false, ScrollBars = RichTextBoxScrollBars.Both, Font = new Font("Consolas", 10.5f)
    };
    readonly ViewerToolbar bar = new ViewerToolbar();
    readonly ToolStripLabel position = new ToolStripLabel { Name = "textPosition", Alignment = ToolStripItemAlignment.Right };
    readonly ToolStripDropDownButton encoding = new ToolStripDropDownButton { Name = "textEncoding" };
    readonly ToolStripDropDownButton lineEnds = new ToolStripDropDownButton { Name = "textNewline" };
    readonly ToolStripButton wrap, direction;
    readonly ToolStripItem formatItem, checkItem;
    readonly TableLayoutPanel findPanel = new TableLayoutPanel { Name = "textFind", Dock = DockStyle.Top, AutoSize = true, ColumnCount = 8, Visible = false,
        Padding = new Padding(6, 2, 6, 2) };
    internal readonly TextBox FindBox = new TextBox { Name = "textFindText", Width = 220 };
    internal readonly TextBox ReplaceBox = new TextBox { Name = "textReplaceText", Width = 220 };
    readonly CheckBox matchCase = new CheckBox { Name = "textMatchCase", AutoSize = true };
    readonly List<KeyValuePair<Control, string>> labels = new List<KeyValuePair<Control, string>>();
    readonly Timer recolor = new Timer { Interval = 450 };
    ITextDocument tom;
    TextContent pending;
    internal static readonly List<string> Trace = new List<string>();
    internal static string TraceText() { lock (Trace) { return string.Join(" | ", Trace.ToArray()); } }
    internal void Mark(string stage) {
        string line = stage + ": len=" + Editor.TextLength + " handle=" + Editor.IsHandleCreated + " parent=" + (Editor.Parent != null) + " visible=" + Editor.Visible;
        lock (Trace) { if (Trace.Count < 200) Trace.Add(line); }
    }
    bool rtl, loading, tomFailed;
    int revision, savedRevision;
    string savedDigest;
    internal string Format { get; private set; }
    internal string EncodingKey { get; private set; }
    internal string Newline { get; private set; }
    internal bool MixedNewlines { get; private set; }
    internal int Revision { get { return revision; } }
    internal bool Dirty { get { return revision != savedRevision; } }
    internal string StatusText { get { return position.Text; } }
    internal bool LiveColors { get { return tom != null && !tomFailed; } }

    internal TextView(TextContent content, string extension, bool arabic, DocumentTab ownerTab, Shell shell, Action update)
    {
        tab = ownerTab; workspace = shell; refresh = update;
        Dock = DockStyle.Fill;
        Format = TextFiles.Format(extension);
        savedDigest = content.Digest;

        WorkspaceText.AddCommand(bar, "Find").Click += delegate { ShowFind(false); };
        WorkspaceText.AddCommand(bar, "Replace").Click += delegate { ShowFind(true); };
        WorkspaceText.AddCommand(bar, "Go to line…").Click += delegate { GoToLine(); };
        bar.Items.Add(new ToolStripSeparator());
        wrap = new ToolStripButton { Name = "textWrap", Tag = "Wrap lines", CheckOnClick = true };
        wrap.CheckedChanged += delegate { Editor.WordWrap = wrap.Checked; };
        direction = new ToolStripButton { Name = "textDirection", Tag = "Right to left", CheckOnClick = true };
        direction.CheckedChanged += delegate { Editor.RightToLeft = direction.Checked ? RightToLeft.Yes : RightToLeft.No; };
        bar.Items.Add(wrap);
        bar.Items.Add(direction);
        WorkspaceText.AddCommand(bar, "Zoom out").Click += delegate { Editor.ZoomFactor = Math.Max(0.5f, Editor.ZoomFactor - 0.1f); };
        WorkspaceText.AddCommand(bar, "Zoom in").Click += delegate { Editor.ZoomFactor = Math.Min(4f, Editor.ZoomFactor + 0.1f); };
        bar.Items.Add(new ToolStripSeparator());
        formatItem = WorkspaceText.AddCommand(bar, "Format document");
        formatItem.Name = "textFormat";
        formatItem.Click += delegate { FormatDocument(); };
        checkItem = WorkspaceText.AddCommand(bar, "Check structure");
        checkItem.Name = "textCheck";
        checkItem.Click += delegate { CheckStructure(true); };
        formatItem.Visible = checkItem.Visible = Format == "JSON" || Format == "XML";
        bar.Items.Add(encoding);
        bar.Items.Add(lineEnds);
        bar.Items.Add(position);
        BuildFind();

        Editor.TextChanged += delegate {
            if (loading || Editor.Creating) return;
            revision++;
            tab.Dirty = Dirty;
            recolor.Stop(); recolor.Start();
            refresh();
        };
        Editor.SelectionChanged += delegate { ShowPosition(); };
        Editor.KeyDown += OnKeys;
        recolor.Tick += delegate { recolor.Stop(); Colorize(false); };
        Controls.Add(Editor);
        Controls.Add(findPanel);
        Controls.Add(bar);
        Editor.HandleCreated += delegate { Mark("handle created"); ConnectTom(); };
        Editor.HandleDestroyed += delegate { Mark("handle destroyed"); };
        pending = content;
        Show(content, true);
        Mark("constructed");
        SetLanguage(arabic);
    }

    // The theme sets the control's text color, which paints over every run;
    // the shell calls this after each theme pass.
    internal void Recolor() { Colorize(true); }

    // Theme colors and re-parenting make the RichEdit report a change although
    // no character changed; those passes run quietly so the tab is not marked edited.
    internal void Quiet(Action change) {
        bool was = loading;
        loading = true;
        try { change(); } finally { loading = was; }
    }

    // Called once the view is parented and visible. The text is loaded
    // before the RichEdit window exists; if that did not survive handle
    // creation or re-parenting, load it again now that the window is stable.
    internal void Ready() {
        Mark("ready");
        var content = pending;
        pending = null;
        if (content != null && Editor.TextLength == 0 && content.Text.Length > 0) {
            Mark("reloading");
            Show(content, true);
            Mark("reloaded");
        }
        // Everything that ran while the view was being attached is setup, not an edit.
        revision = savedRevision = 0;
        tab.Dirty = false;
        Editor.Modified = false;
    }

    void ConnectTom() {
        try {
            IntPtr ole;
            SendMessage(Editor.Handle, EM_GETOLEINTERFACE, IntPtr.Zero, out ole);
            if (ole == IntPtr.Zero) return;
            try { tom = Marshal.GetObjectForIUnknown(ole) as ITextDocument; }
            finally { Marshal.Release(ole); }
        } catch (Exception) { tom = null; }
    }

    void BuildFind() {
        Func<string, string, Button> button = (name, key) => {
            var b = new Button { Name = name, AutoSize = true, Margin = new Padding(3, 1, 3, 1) };
            labels.Add(new KeyValuePair<Control, string>(b, key));
            return b;
        };
        var next = button("textFindNext", "Find next");
        var previous = button("textFindPrevious", "Find previous");
        var replace = button("textReplaceOne", "Replace");
        var replaceAll = button("textReplaceAll", "Replace all");
        var close = button("textFindClose", "Close");
        labels.Add(new KeyValuePair<Control, string>(matchCase, "Match case"));
        next.Click += delegate { Find(false); };
        previous.Click += delegate { Find(true); };
        replace.Click += delegate { ReplaceOne(); };
        replaceAll.Click += delegate { ReplaceAll(); };
        close.Click += delegate { findPanel.Visible = false; Editor.Focus(); };
        FindBox.KeyDown += (s, e) => {
            if (e.KeyCode == Keys.Enter) { Find(e.Shift); e.SuppressKeyPress = true; }
            else if (e.KeyCode == Keys.Escape) { findPanel.Visible = false; Editor.Focus(); e.SuppressKeyPress = true; }
        };
        ReplaceBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { ReplaceOne(); e.SuppressKeyPress = true; } };
        findPanel.Controls.AddRange(new Control[] { FindBox, next, previous, matchCase, ReplaceBox, replace, replaceAll, close });
    }

    internal void SetLanguage(bool arabic) {
        rtl = arabic;
        WorkspaceText.SetLanguage(bar, rtl);
        foreach (ToolStripButton toggle in new[] { wrap, direction }) {
            toggle.Text = WorkspaceText.Get((string)toggle.Tag, rtl);
            toggle.AccessibleName = toggle.Text;
        }
        foreach (var pair in labels) pair.Key.Text = WorkspaceText.Get(pair.Value, rtl);
        FindBox.AccessibleName = WorkspaceText.Get("Find", rtl);
        ReplaceBox.AccessibleName = WorkspaceText.Get("Replace with", rtl);
        findPanel.RightToLeft = rtl ? RightToLeft.Yes : RightToLeft.No;
        bar.AccessibleName = WorkspaceText.Get("Text tools", rtl);
        encoding.ToolTipText = WorkspaceText.Get("Encoding", rtl);
        lineEnds.ToolTipText = WorkspaceText.Get("Line endings", rtl);
        BuildMenus();
        ShowPosition();
    }

    void BuildMenus() {
        encoding.Text = TextFiles.EncodingLabel(EncodingKey);
        encoding.DropDownItems.Clear();
        encoding.DropDownItems.Add(new ToolStripLabel(WorkspaceText.Get("Save with", rtl)) { Enabled = false });
        foreach (var key in TextFiles.EncodingKeys) {
            string chosen = key;
            var item = new ToolStripMenuItem(TextFiles.EncodingLabel(key)) { Name = "textSaveAs-" + key, Checked = key == EncodingKey };
            item.Click += delegate { ChangeEncoding(chosen); };
            encoding.DropDownItems.Add(item);
        }
        encoding.DropDownItems.Add(new ToolStripSeparator());
        encoding.DropDownItems.Add(new ToolStripLabel(WorkspaceText.Get("Reopen as", rtl)) { Enabled = false });
        foreach (var key in TextFiles.EncodingKeys.Where(k => k != "utf-8-bom")) {
            string chosen = key;
            var item = new ToolStripMenuItem(TextFiles.EncodingLabel(key)) { Name = "textReopen-" + key, Enabled = tab.FilePath != null };
            item.Click += delegate { Reopen(chosen); };
            encoding.DropDownItems.Add(item);
        }
        lineEnds.Text = Newline == "\r\n" ? "CRLF" : Newline == "\n" ? "LF" : "CR";
        lineEnds.DropDownItems.Clear();
        foreach (var pair in new[] { new[] { "\r\n", "Windows (CRLF)" }, new[] { "\n", "Unix and macOS (LF)" }, new[] { "\r", "Classic Mac (CR)" } }) {
            string chosen = pair[0];
            var item = new ToolStripMenuItem(WorkspaceText.Get(pair[1], rtl)) { Checked = chosen == Newline,
                Name = "textNewline-" + (chosen == "\r\n" ? "crlf" : chosen == "\n" ? "lf" : "cr") };
            item.Click += delegate {
                if (Newline == chosen) return;
                Newline = chosen; MixedNewlines = false; MarkChanged(); BuildMenus(); ShowPosition();
            };
            lineEnds.DropDownItems.Add(item);
        }
    }

    void MarkChanged() {
        revision++;
        tab.Dirty = Dirty;
        refresh();
    }

    void ChangeEncoding(string key) {
        if (key == EncodingKey) return;
        try { TextFiles.Encode(Editor.Text, key, Newline); }
        catch (EncoderFallbackException) {
            workspace.WorkspacePrompt("TextEncodingLoss", tab.Title, "Some characters cannot be stored in that encoding. Keep UTF-8 for this text.");
            return;
        }
        EncodingKey = key;
        MarkChanged();
        BuildMenus();
    }

    async void Reopen(string key) {
        if (tab.Busy || tab.FilePath == null) return;
        if (Dirty && workspace.WorkspacePrompt("TextReopenDiscard", tab.Title,
                "Reading the file again discards unsaved edits. Continue?", "Continue") != DialogResult.Yes) return;
        string path = tab.FilePath;
        tab.Busy = true; refresh();
        try {
            var content = await Task.Run(() => TextFiles.Load(path, key));
            savedDigest = content.Digest;
            Show(content, false);
        } catch (Exception) {
            workspace.WorkspacePrompt("TextReopenFailed", tab.Title, "This file cannot be read with that encoding.");
        } finally { tab.Busy = false; refresh(); }
    }

    void Show(TextContent content, bool first) {
        // Text assigned before the window exists did not survive creation on
        // Windows; make the window first.
        if (!Editor.IsHandleCreated) { IntPtr created = Editor.Handle; }
        loading = true;
        try {
            EncodingKey = content.EncodingKey;
            Newline = content.Newline;
            MixedNewlines = content.MixedNewlines;
            bool right = TextFiles.StartsRightToLeft(content.Text);
            var tokens = TextFiles.Tokens(content.Text, Format);
            if (tokens.Count > 0) Editor.Rtf = BuildRtf(content.Text, tokens);
            else Editor.Text = content.Text;
            direction.Checked = right;
            wrap.Checked = Format == "Text" || Format == "Markdown";
            Editor.Select(0, 0);
            if (Editor.IsHandleCreated) SendMessage(Editor.Handle, EM_EMPTYUNDOBUFFER, IntPtr.Zero, IntPtr.Zero);
            Editor.Modified = false;
            revision = savedRevision = 0;
            tab.Dirty = false;
        } finally { loading = false; }
        if (!first) BuildMenus();
        ShowPosition();
    }

    internal string ContentText { get { return Editor.Text; } }

    // ---- Colors --------------------------------------------------------

    bool DarkTheme { get { return Editor.BackColor.GetBrightness() < 0.45f; } }

    Color ColorOf(TextFiles.Kind kind) {
        bool dark = DarkTheme;
        switch (kind) {
            case TextFiles.Kind.Key: return dark ? Color.FromArgb(0x9C, 0xDC, 0xFE) : Color.FromArgb(0x04, 0x51, 0xA5);
            case TextFiles.Kind.String: return dark ? Color.FromArgb(0xCE, 0x91, 0x78) : Color.FromArgb(0xA3, 0x15, 0x15);
            case TextFiles.Kind.Number: return dark ? Color.FromArgb(0xB5, 0xCE, 0xA8) : Color.FromArgb(0x09, 0x86, 0x58);
            case TextFiles.Kind.Keyword: return dark ? Color.FromArgb(0x56, 0x9C, 0xD6) : Color.FromArgb(0x00, 0x00, 0xCC);
            case TextFiles.Kind.Comment: return dark ? Color.FromArgb(0x6A, 0x99, 0x55) : Color.FromArgb(0x00, 0x80, 0x00);
            case TextFiles.Kind.Tag: return dark ? Color.FromArgb(0x56, 0x9C, 0xD6) : Color.FromArgb(0x80, 0x00, 0x00);
            case TextFiles.Kind.Attribute: return dark ? Color.FromArgb(0x9C, 0xDC, 0xFE) : Color.FromArgb(0xC4, 0x1A, 0x16);
            case TextFiles.Kind.Heading: return dark ? Color.FromArgb(0x4F, 0xC1, 0xFF) : Color.FromArgb(0x00, 0x5A, 0x9E);
            case TextFiles.Kind.Code: return dark ? Color.FromArgb(0xD7, 0xBA, 0x7D) : Color.FromArgb(0x79, 0x5E, 0x26);
            case TextFiles.Kind.Link: return dark ? Color.FromArgb(0x4E, 0xC9, 0xB0) : Color.FromArgb(0x26, 0x7F, 0x99);
            case TextFiles.Kind.Emphasis: return dark ? Color.FromArgb(0xC5, 0x86, 0xC0) : Color.FromArgb(0xAF, 0x00, 0xDB);
            default: return Editor.ForeColor;
        }
    }

    internal Color ColorAt(int index) {
        int start = Editor.SelectionStart, length = Editor.SelectionLength;
        loading = true;
        try {
            Editor.Select(index, 1);
            return Editor.SelectionColor;
        } finally { Editor.Select(start, length); loading = false; }
    }

    internal Color ExpectedColor(TextFiles.Kind kind) { return ColorOf(kind); }

    string BuildRtf(string text, List<TextToken> tokens) {
        var kinds = Enum.GetValues(typeof(TextFiles.Kind)).Cast<TextFiles.Kind>().ToList();
        var rtf = new StringBuilder(text.Length * 2 + 512);
        rtf.Append("{\\rtf1\\ansi\\deff0{\\fonttbl{\\f0\\fmodern ").Append(Editor.Font.Name).Append(";}}{\\colortbl ;");
        foreach (var kind in kinds) { var c = ColorOf(kind); rtf.AppendFormat("\\red{0}\\green{1}\\blue{2};", c.R, c.G, c.B); }
        rtf.Append("}\\f0\\fs").Append((int)Math.Round(Editor.Font.SizeInPoints * 2)).Append("\\cf1 ");
        int at = 0;
        foreach (var token in tokens.OrderBy(t => t.Start)) {
            if (token.Start < at) continue;
            Escape(rtf, text, at, token.Start - at);
            rtf.Append("\\cf").Append(kinds.IndexOf(token.Kind) + 1).Append(' ');
            Escape(rtf, text, token.Start, token.Length);
            rtf.Append("\\cf1 ");
            at = token.Start + token.Length;
        }
        Escape(rtf, text, at, text.Length - at);
        return rtf.Append('}').ToString();
    }

    static void Escape(StringBuilder rtf, string text, int start, int length) {
        for (int i = start; i < start + length; i++) {
            char c = text[i];
            if (c == '\\' || c == '{' || c == '}') rtf.Append('\\').Append(c);
            else if (c == '\n') rtf.Append("\\par\n");
            else if (c == '\t') rtf.Append("\\tab ");
            else if (c > 127) rtf.Append("\\u").Append((short)c).Append('?');
            else rtf.Append(c);
        }
    }

    // After edits, recolor the visible part (with a margin) from tokens of the
    // whole text. Colors never enter the undo history; without the Text
    // Object Model they are left as they are rather than polluting undo.
    void Colorize(bool everything) {
        if (Format == "Text" || tom == null || tomFailed || Editor.TextLength > TextFiles.HighlightLimit) return;
        string text = Editor.Text;
        var tokens = TextFiles.Tokens(text, Format);
        int from = 0, to = text.Length;
        if (!everything || tokens.Count > 20000) {
            from = Math.Max(0, Editor.GetCharIndexFromPosition(new Point(0, 0)) - 2000);
            to = Math.Min(text.Length, Editor.GetCharIndexFromPosition(new Point(Editor.ClientSize.Width, Editor.ClientSize.Height)) + 2000);
        }
        int start = Editor.SelectionStart, length = Editor.SelectionLength;
        var scroll = Point.Empty;
        SendMessage(Editor.Handle, EM_GETSCROLLPOS, IntPtr.Zero, ref scroll);
        loading = true;
        bool suspended = false, frozen = false;
        try {
            tom.Undo(tomSuspend); suspended = true;
            tom.Freeze(); frozen = true;
            Editor.Select(from, to - from);
            Editor.SelectionColor = Editor.ForeColor;
            foreach (var token in tokens) {
                if (token.Start + token.Length < from || token.Start > to) continue;
                Editor.Select(token.Start, token.Length);
                Editor.SelectionColor = ColorOf(token.Kind);
            }
        } catch (COMException) { tomFailed = true; }
        catch (InvalidCastException) { tomFailed = true; }
        finally {
            Editor.Select(start, length);
            SendMessage(Editor.Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref scroll);
            try {
                if (frozen) tom.Unfreeze();
                if (suspended) tom.Undo(tomResume);
            } catch (COMException) { tomFailed = true; }
            loading = false;
        }
    }

    // ---- Commands ------------------------------------------------------

    void OnKeys(object sender, KeyEventArgs e) {
        if (e.Control && e.KeyCode == Keys.F) { ShowFind(false); e.SuppressKeyPress = true; }
        else if (e.Control && e.KeyCode == Keys.H) { ShowFind(true); e.SuppressKeyPress = true; }
        else if (e.Control && e.KeyCode == Keys.G) { GoToLine(); e.SuppressKeyPress = true; }
        else if (e.KeyCode == Keys.F3) { Find(e.Shift); e.SuppressKeyPress = true; }
        else if (e.Control && e.Shift && e.KeyCode == Keys.R) { direction.Checked = !direction.Checked; e.SuppressKeyPress = true; }
    }

    internal void ShowFind(bool replace) {
        findPanel.Visible = true;
        ReplaceBox.Enabled = !tab.ReadOnly;
        if (Editor.SelectionLength > 0 && Editor.SelectionLength < 200 && !Editor.SelectedText.Contains("\n")) FindBox.Text = Editor.SelectedText;
        (replace && !tab.ReadOnly ? ReplaceBox : FindBox).Focus();
        FindBox.SelectAll();
    }

    internal bool Find(bool backwards) {
        string term = FindBox.Text;
        if (term.Length == 0) return false;
        var options = matchCase.Checked ? RichTextBoxFinds.MatchCase : RichTextBoxFinds.None;
        int found;
        if (backwards) {
            found = Editor.SelectionStart > 0 ? Editor.Find(term, 0, Editor.SelectionStart, options | RichTextBoxFinds.Reverse) : -1;
            if (found < 0) found = Editor.Find(term, 0, Editor.TextLength, options | RichTextBoxFinds.Reverse);
        } else {
            int from = Math.Min(Editor.TextLength, Editor.SelectionStart + Editor.SelectionLength);
            found = from < Editor.TextLength ? Editor.Find(term, from, Editor.TextLength, options) : -1;
            if (found < 0) found = Editor.Find(term, 0, Editor.TextLength, options);
        }
        if (found < 0) { position.Text = WorkspaceText.Get("Not found", rtl); return false; }
        Editor.Select(found, term.Length);
        Editor.ScrollToCaret();
        return true;
    }

    bool SelectionMatches() {
        return Editor.SelectionLength == FindBox.Text.Length && FindBox.Text.Length > 0 &&
            String.Compare(Editor.SelectedText, FindBox.Text, matchCase.Checked ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) == 0;
    }

    internal void ReplaceOne() {
        if (tab.ReadOnly) return;
        if (SelectionMatches()) Editor.SelectedText = ReplaceBox.Text;
        Find(false);
    }

    internal int ReplaceAll() {
        if (tab.ReadOnly || FindBox.Text.Length == 0) return 0;
        string text = Editor.Text;
        var pattern = new Regex(Regex.Escape(FindBox.Text), matchCase.Checked ? RegexOptions.CultureInvariant : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        int count = pattern.Matches(text).Count;
        if (count > 0) {
            string replacement = ReplaceBox.Text;
            string result = pattern.Replace(text, m => replacement);
            Editor.SelectAll();
            Editor.SelectedText = result;     // one undo step
            Editor.Select(0, 0);
            Colorize(true);
        }
        position.Text = String.Format(WorkspaceText.Get("Replaced {0}.", rtl), count);
        return count;
    }

    void GoToLine() {
        int line = Editor.GetLineFromCharIndex(Editor.SelectionStart) + 1, lines = Math.Max(1, Editor.Lines.Length);
        string typed = workspace.AskValue(FindForm(), "textGoTo", String.Format(WorkspaceText.Get("Go to line (1–{0})", rtl), lines),
            line.ToString(System.Globalization.CultureInfo.InvariantCulture));
        int target;
        if (typed == null || !Int32.TryParse(WorkspaceText.WesternDigits(typed), out target)) return;
        GoTo(target);
    }

    internal void GoTo(int line) {
        int lines = Math.Max(1, Editor.Lines.Length);
        line = Math.Max(1, Math.Min(lines, line));
        Editor.Select(Editor.GetFirstCharIndexFromLine(line - 1), 0);
        Editor.ScrollToCaret();
        Editor.Focus();
    }

    // Null when well formed, otherwise the parser's message.
    internal string CheckStructure(bool show) {
        string problem;
        if (Format == "JSON") { object ignored; problem = TextFiles.CheckJson(Editor.Text, out ignored); }
        else if (Format == "XML") problem = TextFiles.CheckXml(Editor.Text);
        else return null;
        if (show) position.Text = problem == null ? WorkspaceText.Get("Structure is valid.", rtl) :
            WorkspaceText.Get("Structure problem:", rtl) + " " + problem;
        return problem;
    }

    internal bool FormatDocument() {
        if (tab.ReadOnly || CheckStructure(true) != null) return false;
        string formatted = Format == "JSON" ? TextFiles.FormatJson(Editor.Text) : TextFiles.FormatXml(Editor.Text);
        if (formatted == Editor.Text) return true;
        Editor.SelectAll();
        Editor.SelectedText = formatted;
        Editor.Select(0, 0);
        Colorize(true);
        return true;
    }

    void ShowPosition() {
        if (loading) return;
        int index = Editor.SelectionStart, line = Editor.GetLineFromCharIndex(index);
        int column = index - Editor.GetFirstCharIndexFromLine(line) + 1;
        position.Text = String.Format(WorkspaceText.Get("Line {0}, column {1}", rtl), line + 1, column) + " · " + Format +
            (MixedNewlines ? " · " + WorkspaceText.Get("mixed line endings", rtl) : "") +
            (Editor.TextLength > TextFiles.HighlightLimit && Format != "Text" ? " · " + WorkspaceText.Get("large file, no colors", rtl) : "");
    }

    // ---- Mo Arabic -----------------------------------------------------

    const string Harakat = "\u064B\u064C\u064D\u064E\u064F\u0650\u0651\u0652\u0670";
    const int ArabicLimit = 64000;
    string pendingSelection;
    int pendingStart = -1;

    // The same marks as the office editors; each insert is one undo step.
    internal bool InsertArabic(string character) {
        if (tab.ReadOnly || character == null || character.Length != 1) return false;
        int end = Editor.SelectionStart + Editor.SelectionLength;
        Editor.Select(end, 0);
        Editor.SelectedText = character;
        return true;
    }

    internal static string WithoutHarakat(string value) {
        var kept = new StringBuilder(value.Length);
        foreach (char c in value) if (Harakat.IndexOf(c) < 0) kept.Append(c);
        return kept.ToString();
    }

    // "ok" with the count and a sample, or empty, limit, context.
    internal string PrepareClear(out int count, out string sample) {
        count = 0; sample = "";
        pendingSelection = null; pendingStart = -1;
        if (tab.ReadOnly) return "context";
        string value = Editor.SelectedText;
        if (value.Length > ArabicLimit) return "limit";
        string clean = WithoutHarakat(value);
        if (clean == value) return "empty";
        count = value.Length - clean.Length;
        sample = clean.Length > 100 ? clean.Substring(0, 100) : clean;
        pendingSelection = value; pendingStart = Editor.SelectionStart;
        return "ok";
    }

    internal string ApplyClear() {
        string value = pendingSelection;
        int start = pendingStart;
        pendingSelection = null; pendingStart = -1;
        if (value == null || Editor.SelectionStart != start || Editor.SelectedText != value) return "changed";
        Editor.SelectedText = WithoutHarakat(value);
        return "ok";
    }

    internal bool UndoEdit() { if (!Editor.CanUndo) return false; Editor.Undo(); return true; }
    internal bool RedoEdit() { if (!Editor.CanRedo) return false; Editor.Redo(); return true; }

    // ---- Saving --------------------------------------------------------

    internal byte[] CurrentBytes() { return TextFiles.Encode(Editor.Text, EncodingKey, Newline); }

    // Recovery keeps every character whatever the chosen encoding.
    internal byte[] RecoveryBytes() { return TextFiles.Encode(Editor.Text, "utf-8-bom", Newline); }

    internal async Task Save(string destination, string mode) {
        byte[] bytes;
        try { bytes = CurrentBytes(); }
        catch (EncoderFallbackException) { throw new System.IO.IOException("TextEncodingLoss"); }
        int at = revision;
        string expected = savedDigest;
        string digest = await Task.Run(() => mode == "update" ? TextFiles.Update(destination, bytes, expected) : TextFiles.PublishNew(destination, bytes));
        if (mode == "save_copy") return;
        savedDigest = digest;
        savedRevision = at;
        tab.Dirty = Dirty;
        BuildMenus();
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            recolor.Dispose();
            if (tom != null) { try { Marshal.ReleaseComObject(tom); } catch (ArgumentException) { } tom = null; }
        }
        base.Dispose(disposing);
    }
}
