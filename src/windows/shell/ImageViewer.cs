using System;
using System.Drawing;
using System.IO;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Media.Imaging;

// Windows Imaging Component reads metadata before allocating the decoded frame.
internal sealed class ImageViewer : Panel
{
    Bitmap bitmap;
    bool rtl;
    readonly ViewerToolbar bar = new ViewerToolbar();
    readonly DocumentTab tab;
    readonly Action refresh;
    readonly Shell workspace;
    readonly List<RotateFlipType> history = new List<RotateFlipType>();
    int position, saved;
    internal int Revision { get; private set; }
    readonly ToolStripItem indicator, imageState;
    readonly DocumentCanvas canvas;
    internal Bitmap CloneImage() { return (Bitmap)bitmap.Clone(); }
    internal bool Dirty { get { return saved != position; } }
    readonly PictureBox picture;
    int zoom = 100;

    // Only the open path asks for the wider set; batch steps, scanning and Writer pictures keep JPEG and PNG.
    internal static Bitmap LoadBitmap(string path, bool lowMemory = false, bool viewing = false)
    {
        string full = Path.GetFullPath(path);
        var drive = new DriveInfo(Path.GetPathRoot(full));
        if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable)
            throw new IOException("LocalImageRequired");
        if (full.Substring(2).Contains(":")) throw new IOException("UnsupportedImagePath");
        for (FileSystemInfo item = new FileInfo(full); item != null; ) {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("RedirectedImage");
            item = item is FileInfo ? ((FileInfo)item).Directory : ((DirectoryInfo)item).Parent;
        }
        using (var input = File.Open(full, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            if (input.Length > 100L * 1024 * 1024) throw new IOException("ImageTooLarge");
            var frame = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
            bool common = frame is JpegBitmapDecoder || frame is PngBitmapDecoder;
            bool icon = frame is IconBitmapDecoder;
            bool other = frame is BmpBitmapDecoder || frame is GifBitmapDecoder || frame is TiffBitmapDecoder || icon;
            if (!common && !(viewing && other)) throw new IOException("UnsupportedImage");
            // An icon holds one picture in several sizes: show the largest. Anything else with several frames is refused, never cut to its first page.
            if (!icon && frame.Frames.Count != 1) throw new IOException(common ? "UnsupportedImage" : "MultiFrameImage");
            var first = frame.Frames[0];
            if (icon) foreach (var size in frame.Frames) if (size.PixelWidth * size.PixelHeight > first.PixelWidth * first.PixelHeight) first = size;
            if ((long)first.PixelWidth * first.PixelHeight > 24000000) throw new IOException("ImageTooLarge");
            if (lowMemory) {
                var memory = OperationJournal.ReadMemory();
                ulong workingBytes = (ulong)first.PixelWidth * (ulong)first.PixelHeight * 12;
                if (memory != null && memory.Available < workingBytes + (96UL << 20)) throw new IOException("ImageMemoryPressure");
            }
            var pixels = new System.Windows.Media.Imaging.FormatConvertedBitmap(first, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var bitmap = new Bitmap(first.PixelWidth, first.PixelHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try {
                var bounds = new Rectangle(Point.Empty, bitmap.Size);
                var data = bitmap.LockBits(bounds, System.Drawing.Imaging.ImageLockMode.WriteOnly, bitmap.PixelFormat);
                try { pixels.CopyPixels(System.Windows.Int32Rect.Empty, data.Scan0, checked(data.Stride * bitmap.Height), data.Stride); }
                finally { bitmap.UnlockBits(data); }
                return bitmap;
            } catch { bitmap.Dispose(); throw; }
        }
    }

    internal ImageViewer(Bitmap image, bool arabic, DocumentTab ownerTab, Shell workspace, Action update)
    {
        bitmap = image; tab = ownerTab; this.workspace=workspace; refresh = update;
        Dock = DockStyle.Fill;
        picture = new PictureBox { SizeMode = PictureBoxSizeMode.StretchImage, Image = image, Size = image.Size };
        canvas = new DocumentCanvas(picture);
        imageState = bar.Items.Add("");
        var minus = WorkspaceText.AddCommand(bar,"Zoom out");
        var plus = WorkspaceText.AddCommand(bar,"Zoom in");
        var size = bar.Items.Add("100%");
        minus.Click += delegate { SetZoom(Math.Max(25, zoom / 2), size); };
        plus.Click += delegate { SetZoom(Math.Min(400, zoom * 2), size); };
        size.Click += delegate { SetZoom(100, size); };
        indicator = size;
        WorkspaceText.AddCommand(bar,"Fit to window").Click += delegate { canvas.SetView(DocumentCanvas.Fit.Page, 1); };
        WorkspaceText.AddCommand(bar,"Actual size").Click += delegate { SetZoom(100, size); };
        bar.Items.Add(new ToolStripSeparator());
        canvas.Scaled += delegate { zoom = Math.Max(1,canvas.Percent); indicator.Text = zoom + "%"; };
        WorkspaceText.AddCommand(bar,"Rotate 90°").Click += async delegate { await Edit(RotateFlipType.Rotate90FlipNone, 1); };
        WorkspaceText.AddCommand(bar,"Flip horizontally").Click += async delegate { await Edit(RotateFlipType.RotateNoneFlipX, 1); };
        WorkspaceText.AddCommand(bar,"Undo").Click += async delegate {
            if (position == 0) return;
            var op = history[position - 1];
            await Edit(op == RotateFlipType.Rotate90FlipNone ? RotateFlipType.Rotate270FlipNone : op, -1);
        };
        WorkspaceText.AddCommand(bar,"Redo").Click += async delegate {
            if (position < history.Count) await Edit(history[position], 0);
        };
        bar.Items.Add(new ToolStripSeparator());
        WorkspaceText.AddCommand(bar,"Save image as…").Click += async delegate { await SaveImage(); };
        Controls.Add(canvas);
        Controls.Add(bar);
        SetLanguage(arabic);
    }

    internal void SetLanguage(bool arabic)
    {
        rtl=arabic;
        WorkspaceText.SetLanguage(bar,rtl);
        bar.AccessibleName=WorkspaceText.Get("Image tools",rtl);
        UpdateState();
    }

    async Task Edit(RotateFlipType transform, int direction) {
        if (tab.Busy) return;
        tab.Busy = true; Enabled = false; refresh();
        try {
            var next = (Bitmap)bitmap.Clone();
            try { await Task.Run(() => next.RotateFlip(transform)); }
            catch { next.Dispose(); throw; }
            picture.Image = next; bitmap.Dispose(); bitmap = next;
            if (direction == 1) {
                if (saved > position) saved = -1;
                history.RemoveRange(position, history.Count - position);
                history.Add(transform);
            }
            position += direction < 0 ? -1 : 1;
            Revision++;
            tab.Dirty = Dirty;
            canvas.Arrange(); UpdateState();
        } catch (Exception) { workspace.WorkspacePrompt("ImageEditError",tab.Title,"Could not edit this image."); }
        finally { tab.Busy = false; Enabled = true; refresh(); }
    }

    internal async Task<bool> SaveImage(bool copy = false) {
        if (tab.Busy) return false;
        using (var dialog = new SaveFileDialog { Filter = "PNG|*.png|JPEG|*.jpg", AddExtension = true }) {
            if (dialog.ShowDialog(this) != DialogResult.OK) return false;
            bool jpeg = dialog.FilterIndex == 2;
            string path = dialog.FileName;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if ((jpeg && ext != ".jpg" && ext != ".jpeg") || (!jpeg && ext != ".png")) return false;
            if (jpeg && workspace.WorkspacePrompt("ExportLossyImage",tab.Title,
                "JPEG uses lossy compression and replaces transparency with white. Continue?","Continue")!=DialogResult.Yes) return false;
            try { await PublishImage(path, jpeg, copy); return true; }
            catch (Exception) {
                workspace.WorkspacePrompt("ImageSaveError",tab.Title,"Could not save. Choose a new filename.");
                return false;
            }
        }
    }

    internal async Task PublishImage(string path, bool jpeg, bool copy) {
        if (tab.Busy) throw new InvalidOperationException("ImageBusy");
            tab.Busy = true; Enabled = false; refresh();
            try {
                using (var snapshot = (Bitmap)bitmap.Clone()) await Task.Run(delegate {
                    string temp = Path.Combine(Path.GetDirectoryName(path), Guid.NewGuid().ToString("N") + ".tmp");
                    try {
                        using (var file = new FileStream(temp, FileMode.CreateNew)) {
                            if (!jpeg) snapshot.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                            else using (var output = new Bitmap(snapshot.Width, snapshot.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb)) {
                                using (var graphics = Graphics.FromImage(output)) { graphics.Clear(Color.White); graphics.DrawImageUnscaled(snapshot, 0, 0); }
                                output.Save(file, System.Drawing.Imaging.ImageFormat.Jpeg);
                            }
                            file.Flush(true);
                        }
                        File.Move(temp, path);
                    } finally { File.Delete(temp); }
                });
                if (!copy) {
                    saved = position;
                    tab.Dirty = false;
                    tab.FilePath = path;
                    tab.Title = Path.GetFileName(path);
                    tab.Extension = Path.GetExtension(path).ToLowerInvariant();
                    UpdateState();
                }
            } finally { tab.Busy = false; Enabled = true; refresh(); }
    }

    void SetZoom(int value, ToolStripItem indicator) {
        canvas.SetView(DocumentCanvas.Fit.Zoom, value / 100f);
    }
    void UpdateState() {
        imageState.Text = bitmap.Width + " × " + bitmap.Height + "  " + (Dirty ? (WorkspaceText.Get("Unsaved edits",rtl)) : (WorkspaceText.Get("Saved",rtl)));
    }

    protected override void Dispose(bool disposing) {
        if (disposing) { picture.Image = null; bitmap.Dispose(); }
        base.Dispose(disposing);
    }
}
