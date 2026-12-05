using System;
using System.Drawing;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class PdfViewer : Panel
{
    readonly EditorBridge worker = new EditorBridge("pdf_view.py");
    readonly PictureBox picture = new PictureBox { SizeMode = PictureBoxSizeMode.AutoSize };
    readonly DocumentCanvas canvas;
    readonly RichTextBox text = new RichTextBox { Dock = DockStyle.Bottom, Height = 90, ReadOnly = true, DetectUrls = false, Visible = false };
    readonly ViewerToolbar bar = new ViewerToolbar();
    readonly ToolStripTextBox query = new ToolStripTextBox();
    readonly ToolStripLabel state = new ToolStripLabel();
    internal string Snapshot { get { return Path.Combine(worker.Session, "working.pdf"); } }
    readonly string path;
    bool arabic;
    int page, pages, zoom = 100;
    bool rendering, stopping, searching, cancelSearch;
    struct Glyph {
        public int Start, Length;
        public Rectangle Box;
    }
    List<Glyph> glyphs;
    Task<List<Glyph>> loadingGlyphs;
    int generation, selectionStart, selectionEnd, gesture;
    string pageText = "";
    Point anchor, pointer;
    bool dragging;
    ToolStripItem copy, find;
    internal string SelectedText { get { return pageText.Substring(selectionStart, selectionEnd-selectionStart); } }

    async Task<List<Glyph>> LoadGlyphs(int version) {
        var bitmap = picture.Image;
        if (bitmap == null) return null;
        await worker.Call(new { cmd = "glyphs", page, width = bitmap.Width, height = bitmap.Height });
        if (version != generation || stopping) return null;
        var data = await Task.Run(delegate {
            var result = new List<Glyph>();
            using (var file = new BinaryReader(File.OpenRead(Path.Combine(worker.Session, "glyphs.bin")))) {
                if (file.BaseStream.Length > 60000 * 24 || file.BaseStream.Length % 24 != 0) throw new IOException("GlyphLayout");
                while (file.BaseStream.Position < file.BaseStream.Length) {
                    int start = file.ReadInt32(), length = file.ReadInt32();
                    result.Add(new Glyph { Start=start, Length=length,
                        Box=Rectangle.FromLTRB(file.ReadInt32(),file.ReadInt32(),file.ReadInt32(),file.ReadInt32()) });
                }
            }
            return result;
        });
        if (version == generation && !stopping) glyphs = data;
        return glyphs;
    }
    Task<List<Glyph>> GetGlyphs() {
        return loadingGlyphs ?? (loadingGlyphs = LoadGlyphs(generation));
    }
    Point ToPixels(Point point) {
        return new Point((int)(point.X * (double)picture.Image.Width / Math.Max(1,picture.Width)),
                         (int)(point.Y * (double)picture.Image.Height / Math.Max(1,picture.Height)));
    }
    Glyph Nearest(Point point) {
        point = ToPixels(point);
        long nearest = long.MaxValue;
        Glyph best = new Glyph();
        foreach (var g in glyphs) {
            long dx = Math.Max(0, Math.Max(g.Box.Left-point.X, point.X-g.Box.Right));
            long dy = Math.Max(0, Math.Max(g.Box.Top-point.Y, point.Y-g.Box.Bottom));
            long distance = dx*dx + dy*dy;
            if (distance < nearest) { nearest = distance; best = g; if (distance == 0) break; }
        }
        return best;
    }
    void SelectDrag() {
        if (glyphs == null || glyphs.Count == 0 || picture.Image == null) return;
        var first = Nearest(anchor); var last = Nearest(pointer);
        SelectRange(Math.Min(first.Start,last.Start), Math.Max(first.Start+first.Length,last.Start+last.Length));
    }
    void SelectRange(int start, int end) {
        selectionStart = Math.Max(0,Math.Min(start,pageText.Length));
        selectionEnd = Math.Max(selectionStart,Math.Min(end,pageText.Length));
        copy.Enabled = selectionEnd > selectionStart;
        if (highlight != null) highlight.Enabled = copy.Enabled && !editing && !rendering;
        picture.Invalidate();
    }
    void CopyText() {
        if (!copy.Enabled) return;
        try { Clipboard.SetText(SelectedText); }
        catch (ExternalException) { state.Text = WorkspaceText.Get("Clipboard busy",arabic); }
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
        if (!query.Focused && !text.Focused && keyData == (Keys.Control | Keys.C)) { CopyText(); return true; }
        if (!query.Focused && !text.Focused && keyData == (Keys.Control | Keys.Z)) { var t = Step(true); return true; }
        if (!query.Focused && !text.Focused && (keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z))) { var t = Step(false); return true; }
        if (placingNote && keyData == Keys.Escape) { EndNotePlacement(); return true; }
        if (canvas.ContainsFocus && keyData == (Keys.Control | Keys.A)) {
            SelectRange(0,pageText.Length); return true;
        }
        return base.ProcessCmdKey(ref msg,keyData);
    }
    void PaintSelection(object sender, PaintEventArgs e) {
        if (glyphs == null || selectionEnd <= selectionStart || picture.Image == null) return;
        float x = (float)picture.Width/picture.Image.Width, y = (float)picture.Height/picture.Image.Height;
        using (var brush = new SolidBrush(Color.FromArgb(95,SystemColors.Highlight)))
            foreach (var glyph in glyphs) {
                if (glyph.Start < selectionStart || glyph.Start >= selectionEnd) continue;
                var b = glyph.Box;
                e.Graphics.FillRectangle(brush,b.Left*x,b.Top*y,Math.Max(1,b.Width*x),Math.Max(1,b.Height*y));
            }
    }
    internal PdfViewer(string file, bool rtl, DocumentTab ownerTab = null, Shell workspace = null, Action update = null) {
        path = file; tab = ownerTab; shell = workspace; refresh = update ?? delegate { };
        Dock = DockStyle.Fill;
        canvas = new DocumentCanvas(picture);
        canvas.Scaled += UpdatePageIndicator;
        Controls.Add(canvas); Controls.Add(text); Controls.Add(bar);
        WorkspaceText.AddCommand(bar,"Previous").Click += async delegate { if (page > 0) await Change(page - 1, zoom); };
        WorkspaceText.AddCommand(bar,"Next").Click += async delegate { if (page + 1 < pages) await Change(page + 1, zoom); };
        bar.Items.Add(new ToolStripSeparator());
        WorkspaceText.AddCommand(bar,"Zoom out").Click += async delegate { await Change(page, zoom == 200 ? 150 : Math.Max(50, zoom - 25)); };
        WorkspaceText.AddCommand(bar,"Zoom in").Click += async delegate { await Change(page, zoom >= 150 ? 200 : zoom + 25); };
        WorkspaceText.AddCommand(bar,"Fit width").Click += delegate { canvas.SetView(DocumentCanvas.Fit.Width, 1); };
        WorkspaceText.AddCommand(bar,"Fit page").Click += delegate { canvas.SetView(DocumentCanvas.Fit.Page, 1); };
        bar.Items.Add(new ToolStripSeparator());
        copy = WorkspaceText.AddCommand(bar,"Copy");
        copy.Enabled = false; copy.Click += delegate { CopyText(); };
        picture.Cursor = Cursors.IBeam;
        picture.Paint += PaintSelection;
        picture.MouseDown += async delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left || rendering || stopping || picture.Image == null || placingNote) return;
            if (BeginAreaDrag(e.Location)) return;
            int current = ++gesture;
            anchor = pointer = e.Location; dragging = true; picture.Capture = true; canvas.Focus();
            try { await GetGlyphs(); if (current == gesture && !stopping) SelectDrag(); }
            catch (Exception) { if (!stopping) state.Text = WorkspaceText.Get("Text selection unavailable",arabic); }
        };
        picture.MouseMove += delegate(object sender, MouseEventArgs e) {
            if (MoveAreaDrag(e.Location)) return;
            if (dragging) { pointer=e.Location; SelectDrag(); }
        };
        picture.MouseUp += async delegate(object sender, MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && await EndAreaDrag(e.Location)) return;
            if (e.Button == MouseButtons.Left && dragging) { pointer=e.Location; dragging=false; picture.Capture=false; SelectDrag(); }
        };
        WorkspaceText.AddCommand(bar,"Page text").Click += delegate { text.Visible = !text.Visible; if (text.Visible) text.Focus(); };
        query.MaxLength = 256; bar.Items.Add(query);
        find = WorkspaceText.AddCommand(bar,"Find in PDF");
        find.Click += async delegate { await Find(find); };
        query.KeyDown += async delegate(object sender, KeyEventArgs args) {
            if (args.KeyCode == Keys.Enter) { args.SuppressKeyPress = true; await Find(find); }
        };
        bar.Items.Add(new ToolStripSeparator());
        AddEditCommands();
        bar.Items.Add(state);
        picture.MouseClick += async delegate(object sender, MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && placingNote) await PlaceNote(e.Location);
        };
        SetLanguage(rtl);
    }

    internal void SetLanguage(bool rtl)
    {
        arabic=rtl;
        WorkspaceText.SetLanguage(bar,rtl);
        bar.AccessibleName=WorkspaceText.Get("PDF tools",rtl);
        UpdateEditState();
        text.AccessibleName=WorkspaceText.Get("Page text",rtl);
        query.AccessibleName=WorkspaceText.Get("Find in PDF",rtl);
        if(searching) find.Text=find.AccessibleName=WorkspaceText.Get("Cancel search",rtl);
    }

    async Task Find(ToolStripItem action) {
        if (searching) { cancelSearch = true; return; }
        string needle = query.Text;
        if (rendering || stopping || needle.Length == 0) return;
        searching = true; cancelSearch = false;
        action.Text = action.AccessibleName = WorkspaceText.Get("Cancel search",arabic);
        try {
            int index = pageText.IndexOf(needle, selectionEnd, StringComparison.OrdinalIgnoreCase);
            for (int checkedPages = 0; index < 0 && checkedPages < pages - 1; ) {
                int count = Math.Min(8, pages - 1 - checkedPages);
                int first = (page + 1 + checkedPages) % pages;
                var reply = await worker.Call(new { cmd = "find", page = first, count, query = needle });
                if (cancelSearch || stopping || IsDisposed) return;
                int match = Convert.ToInt32(reply["match"]);
                if (match >= 0) {
                    await Render(match, zoom);
                    if (stopping || IsDisposed) return;
                    index = pageText.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
                    break;
                }
                checkedPages += count;
            }
            if (index < 0) index = pageText.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (index >= 0) {
                await GetGlyphs();
                if (stopping || IsDisposed) return;
                SelectRange(index,index + needle.Length); canvas.Focus();
                var first = glyphs.FirstOrDefault(g => g.Start >= index && g.Start < selectionEnd);
                if (first.Length > 0 && picture.Height > canvas.Height)
                    canvas.AutoScrollPosition = new Point(-canvas.AutoScrollPosition.X,Math.Max(0,first.Box.Top * picture.Height/picture.Image.Height - canvas.ClientSize.Height/2));
            }
            else state.Text = WorkspaceText.Get("No match",arabic);
        } catch (Exception) { if (!stopping) state.Text = WorkspaceText.Get("Search failed",arabic); }
        finally { searching = false; if (!IsDisposed) action.Text = action.AccessibleName = query.AccessibleName; }
    }

    async Task Change(int index, int percent) {
        if (searching) return;
        try { if (percent != zoom) canvas.SetView(DocumentCanvas.Fit.Zoom, 1); await Render(index, percent); }
        catch (Exception) { if (!IsDisposed) state.Text = WorkspaceText.Get("Could not display page",arabic); }
    }

    internal async Task Render(int index, int percent) {
        if (stopping || rendering || IsDisposed) return;
        rendering = true; bar.Enabled = false;
        try {
            var reply = await worker.Call(new { path, page = index, zoom = percent, password = openPassword });
            renderedWidth = 0;
            if (stopping || IsDisposed) return;
            var next = await Task.Run(delegate {
                using (var output = new Bitmap(Path.Combine(worker.Session, "page.bmp"))) return new Bitmap(output);
            });
            if (stopping || IsDisposed) { next.Dispose(); return; }
            var previous = picture.Image;
            picture.Image = next;
            if (previous != null) previous.Dispose();
            page = index; zoom = percent; pages = Convert.ToInt32(reply["pages"]);
            renderedWidth = next.Width; renderedHeight = next.Height;
            generation++; gesture++; dragging = false; glyphs = null; loadingGlyphs = null;
            pageText = (string)reply["text"]; text.Text = pageText;
            SelectRange(0,0);
            canvas.Arrange();
        }
        finally { rendering = false; if (!IsDisposed) bar.Enabled = true; }
    }

    void UpdatePageIndicator() { state.Text = (page + 1) + " / " + pages + "   " + (int)Math.Round(zoom * canvas.Percent / 100.0) + "%"; }

    internal void CancelLoading() { worker.CancelLoading(); }
    internal Task Stop() { stopping = true; bar.Enabled = false; return Task.Run((Action)worker.Dispose); }

    protected override void Dispose(bool disposing) {
        if (disposing && picture.Image != null) { var image = picture.Image; picture.Image = null; image.Dispose(); }
        base.Dispose(disposing);
    }
}
