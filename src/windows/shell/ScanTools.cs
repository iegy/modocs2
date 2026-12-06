using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Media.Imaging;

// R14 Mo Scan: pages from image files, a scanner or a camera are turned,
// cropped, straightened and cleaned up on this computer, then saved as one
// PDF that can be made searchable with the bundled OCR engine. Originals are
// only read.
internal sealed class ScanPage
{
    internal string Name;
    internal Bitmap Original;   // upright, as imported
    internal Bitmap Image;      // after turning, cropping and straightening
    internal float Dpi;
    internal string Mode = "original";
}

internal static class ScanImaging
{
    internal const int MaxSide = 4200, MaxPages = 500;

    internal static ScanPage Load(string path)
    {
        var page = new ScanPage { Name = Path.GetFileName(path) };
        Bitmap loaded = ImageViewer.LoadBitmap(path, true);
        float scale;
        try {
            ImageConverter.Orient(loaded, ImageConverter.Orientation(path));
            page.Original = Bounded(loaded);
            scale = (float)page.Original.Width / loaded.Width;
        } finally { if (page.Original != loaded) loaded.Dispose(); }
        page.Dpi = PageDpi(page.Original.Size, StoredDpi(path), scale);
        page.Image = Flat(page.Original);
        return page;
    }

    // Very large photos are reduced to MaxSide on their long side: enough for
    // A4 at 350 dpi, and memory stays bounded for hundreds of pages.
    static Bitmap Bounded(Bitmap image)
    {
        int side = Math.Max(image.Width, image.Height);
        if (side <= MaxSide) return image;
        var size = ImageConverter.Fit(image.Size, MaxSide, MaxSide);
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(result)) {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(image, new Rectangle(Point.Empty, size));
        }
        return result;
    }

    static float StoredDpi(string path)
    {
        try {
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
                return (float)frame.DpiX;
            }
        } catch (Exception) { return 0; }
    }

    // A device hands over whatever format it likes (BMP, JPEG, PNG, or a multi-page TIFF from a
    // document feeder) at any resolution (A4 at 600 dpi is 35 megapixels). Every page becomes its own
    // bounded PNG with the same physical size, so the ordinary page loader can take it.
    internal static List<string> ToPngPages(string native, string folder)
    {
        var made = new List<string>();
        try {
            using (var image = Image.FromFile(native)) {
                int frames = 1;
                try { frames = Math.Max(1, image.GetFrameCount(FrameDimension.Page)); } catch (ArgumentException) { }
                if (frames > MaxPages) throw new IOException("TooManyPages");
                for (int frame = 0; frame < frames; frame++) {
                    if (frames > 1) image.SelectActiveFrame(FrameDimension.Page, frame);
                    if ((long)image.Width * image.Height > 200000000L) throw new IOException("ImageTooLarge");
                    var size = ImageConverter.Fit(image.Size, MaxSide, MaxSide);
                    string target = Path.Combine(folder, "scan-" + Guid.NewGuid().ToString("N") + ".png");
                    using (var page = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb)) {
                        float stored = image.HorizontalResolution > 1 ? image.HorizontalResolution : 300;
                        page.SetResolution(stored * size.Width / image.Width, stored * size.Width / image.Width);
                        using (var g = Graphics.FromImage(page)) {
                            g.Clear(Color.White);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(image, new Rectangle(Point.Empty, size));
                        }
                        page.Save(target, ImageFormat.Png);
                    }
                    made.Add(target);
                }
            }
            return made;
        } catch (Exception ex) {
            foreach (string file in made) { try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            if (ex is OutOfMemoryException || ex is ExternalException) throw new IOException("UnreadableImage");
            throw;
        }
    }

    // A scanner records its real resolution; a phone photo says 72 dpi. When the
    // stored value would make a page larger than A3, the page is sized so its
    // long side is A4's (11.69 in) instead.
    internal static float PageDpi(Size pixels, float stored, float scale)
    {
        float dpi = stored * scale;
        float longSide = Math.Max(pixels.Width, pixels.Height);
        if (dpi < 100 || dpi > 1200 || longSide / dpi > 16.6f) dpi = longSide / 11.69f;
        return Math.Max(100, Math.Min(1200, dpi));
    }

    internal static Bitmap Flat(Image image)
    {
        var result = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(result)) {
            g.Clear(Color.White);
            g.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height));
        }
        return result;
    }

    internal static Bitmap Turn(Bitmap image, bool clockwise)
    {
        var result = (Bitmap)image.Clone();
        result.RotateFlip(clockwise ? RotateFlipType.Rotate90FlipNone : RotateFlipType.Rotate270FlipNone);
        return result;
    }

    internal static Bitmap Crop(Bitmap image, Rectangle area)
    {
        area.Intersect(new Rectangle(Point.Empty, image.Size));
        if (area.Width < 16 || area.Height < 16) throw new ArgumentException("CropTooSmall");
        return image.Clone(area, PixelFormat.Format24bppRgb);
    }

    static byte[] Gray(Bitmap image, out int stride)
    {
        var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try {
            stride = data.Stride;
            var bytes = new byte[stride * image.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            var gray = new byte[image.Width * image.Height];
            for (int y = 0; y < image.Height; y++)
                for (int x = 0, i = y * stride; x < image.Width; x++, i += 3)
                    gray[y * image.Width + x] = (byte)((bytes[i] * 29 + bytes[i + 1] * 150 + bytes[i + 2] * 77) >> 8);
            return gray;
        } finally { image.UnlockBits(data); }
    }

    static Bitmap FromGray(byte[] gray, int width, int height)
    {
        var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        var data = result.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try {
            var bytes = new byte[data.Stride * height];
            for (int y = 0; y < height; y++)
                for (int x = 0, i = y * data.Stride; x < width; x++, i += 3)
                    bytes[i] = bytes[i + 1] = bytes[i + 2] = gray[y * width + x];
            Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        } finally { result.UnlockBits(data); }
        return result;
    }

    static int Otsu(byte[] gray)
    {
        var histogram = new long[256];
        foreach (var value in gray) histogram[value]++;
        double total = gray.Length, sum = 0;
        for (int i = 0; i < 256; i++) sum += i * (double)histogram[i];
        double background = 0, weight = 0, best = -1;
        int threshold = 128;
        for (int t = 0; t < 256; t++) {
            weight += histogram[t];
            if (weight == 0) continue;
            double foreground = total - weight;
            if (foreground == 0) break;
            background += t * (double)histogram[t];
            double meanB = background / weight, meanF = (sum - background) / foreground;
            double between = weight * foreground * (meanB - meanF) * (meanB - meanF);
            if (between > best) { best = between; threshold = t; }
        }
        return threshold;
    }

    // Straightening: dark pixels of a reduced copy are projected onto rows at
    // each candidate angle; text lines give the sharpest rows at the true
    // skew. Returns the clockwise skew in degrees (0 when unsure).
    internal static double Skew(Bitmap image)
    {
        var size = ImageConverter.Fit(image.Size, 1000, 1000);
        int[] xs, ys;
        using (var small = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb)) {
            using (var g = Graphics.FromImage(small)) {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(image, new Rectangle(Point.Empty, size));
            }
            int stride;
            byte[] gray;
            using (var even = Enhance(small, "document")) gray = Gray(even, out stride);  // shadows would count as ink
            var px = new List<int>(); var py = new List<int>();
            int marginX = size.Width / 12, marginY = size.Height / 12;  // page edges and desk borders are not text
            for (int i = 0; i < gray.Length; i++) {
                int x = i % size.Width, y = i / size.Width;
                if (gray[i] < 128 && x >= marginX && y >= marginY && x < size.Width - marginX && y < size.Height - marginY) { px.Add(x); py.Add(y); }
            }
            if (px.Count < 200 || px.Count > gray.Length / 2) return 0;
            int step = Math.Max(1, px.Count / 60000);
            xs = px.Where((v, i) => i % step == 0).ToArray();
            ys = py.Where((v, i) => i % step == 0).ToArray();
        }
        int height = size.Width + size.Height;
        Func<double, double> score = degrees => {
            double radians = degrees * Math.PI / 180, sin = Math.Sin(radians), cos = Math.Cos(radians);
            var rows = new int[2 * height + 1];
            for (int i = 0; i < xs.Length; i++) rows[(int)Math.Round(ys[i] * cos - xs[i] * sin) + height]++;
            double total = 0;
            foreach (var count in rows) total += (double)count * count;
            return total;
        };
        double best = 0, bestScore = score(0), zero = bestScore;
        for (double a = -8; a <= 8.001; a += 0.25) { double s = score(a); if (s > bestScore) { bestScore = s; best = a; } }
        for (double a = best - 0.25; a <= best + 0.25; a += 0.05) { double s = score(a); if (s > bestScore) { bestScore = s; best = a; } }
        return bestScore > zero * 1.02 && Math.Abs(best) >= 0.1 ? Math.Round(best, 2) : 0;
    }

    static Bitmap Backdrop(Bitmap image)
    {
        const int cells = 16;
        int width = image.Width, height = image.Height;
        var sums = new double[cells * cells * 3];
        var counts = new int[cells * cells];
        var data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var bytes = new byte[data.Stride * height];
        try { Marshal.Copy(data.Scan0, bytes, 0, bytes.Length); } finally { image.UnlockBits(data); }
        int stride = data.Stride;
        for (int y = 0; y < height; y += 2)
            for (int x = 0; x < width; x += 2) {
                int cell = (y * cells / height) * cells + x * cells / width, i = y * stride + x * 3;
                sums[cell * 3] += bytes[i]; sums[cell * 3 + 1] += bytes[i + 1]; sums[cell * 3 + 2] += bytes[i + 2];
                counts[cell]++;
            }
        for (int c = 0; c < counts.Length; c++)
            for (int k = 0; k < 3; k++) sums[c * 3 + k] /= Math.Max(1, counts[c]);
        var result = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        var target = result.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try {
            var output = new byte[target.Stride * height];
            for (int y = 0; y < height; y++) {
                double fy = Math.Max(0, Math.Min(cells - 1, (y + 0.5) * cells / height - 0.5));
                int y0 = (int)fy, y1 = Math.Min(cells - 1, y0 + 1);
                double ty = fy - y0;
                for (int x = 0; x < width; x++) {
                    double fx = Math.Max(0, Math.Min(cells - 1, (x + 0.5) * cells / width - 0.5));
                    int x0 = (int)fx, x1 = Math.Min(cells - 1, x0 + 1);
                    double tx = fx - x0;
                    for (int k = 0; k < 3; k++) {
                        double top = sums[(y0 * cells + x0) * 3 + k] * (1 - tx) + sums[(y0 * cells + x1) * 3 + k] * tx;
                        double bottom = sums[(y1 * cells + x0) * 3 + k] * (1 - tx) + sums[(y1 * cells + x1) * 3 + k] * tx;
                        output[y * target.Stride + x * 3 + k] = (byte)(top * (1 - ty) + bottom * ty);
                    }
                }
            }
            Marshal.Copy(output, 0, target.Scan0, output.Length);
        } finally { result.UnlockBits(target); }
        return result;
    }

    internal static Bitmap Rotate(Bitmap image, double degrees)
    {
        // The corners the turn uncovers take the colors of the paper beside them
        // (a smooth backdrop of 16x16 cell averages); white corners next to a
        // shadow would turn into black bands in the document look.
        var result = Backdrop(image);
        using (var g = Graphics.FromImage(result)) {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(image.Width / 2f, image.Height / 2f);
            g.RotateTransform((float)degrees);
            g.TranslateTransform(-image.Width / 2f, -image.Height / 2f);
            g.DrawImage(image, new Rectangle(Point.Empty, image.Size));
        }
        return result;
    }

    // "gray" drops color; "document" also evens out shadows and uneven light
    // (each pixel against the local paper brightness) and makes the page black
    // on white, which reads best and keeps files small.
    internal static Bitmap Enhance(Bitmap image, string mode)
    {
        if (mode != "gray" && mode != "document") return (Bitmap)image.Clone();
        int width = image.Width, height = image.Height, stride;
        var gray = Gray(image, out stride);
        if (mode == "gray") return FromGray(gray, width, height);
        int cell = Math.Max(8, Math.Max(width, height) / 64);
        int cw = (width + cell - 1) / cell, ch = (height + cell - 1) / cell;
        var paper = new float[cw * ch];
        var bucket = new int[256];
        for (int cy = 0; cy < ch; cy++)
            for (int cx = 0; cx < cw; cx++) {
                Array.Clear(bucket, 0, 256);
                int count = 0;
                for (int y = cy * cell; y < Math.Min(height, (cy + 1) * cell); y += 2)
                    for (int x = cx * cell; x < Math.Min(width, (cx + 1) * cell); x += 2) { bucket[gray[y * width + x]]++; count++; }
                int seen = 0, level = 255;
                for (int v = 255; v >= 0; v--) { seen += bucket[v]; if (seen * 10 >= count) { level = v; break; } }
                paper[cy * cw + cx] = Math.Max(level, 24);
            }
        var spread = new float[paper.Length];  // the brightest neighbor hides text-filled cells
        for (int cy = 0; cy < ch; cy++)
            for (int cx = 0; cx < cw; cx++) {
                float most = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++) {
                        int x = cx + dx, y = cy + dy;
                        if (x >= 0 && y >= 0 && x < cw && y < ch) most = Math.Max(most, paper[y * cw + x]);
                    }
                spread[cy * cw + cx] = most;
            }
        var even = new byte[gray.Length];
        for (int y = 0; y < height; y++) {
            float fy = Math.Max(0, Math.Min(ch - 1, (y + 0.5f) / cell - 0.5f));
            int y0 = (int)fy, y1 = Math.Min(ch - 1, y0 + 1);
            float ty = fy - y0;
            for (int x = 0; x < width; x++) {
                float fx = Math.Max(0, Math.Min(cw - 1, (x + 0.5f) / cell - 0.5f));
                int x0 = (int)fx, x1 = Math.Min(cw - 1, x0 + 1);
                float tx = fx - x0;
                float local = (spread[y0 * cw + x0] * (1 - tx) + spread[y0 * cw + x1] * tx) * (1 - ty) +
                    (spread[y1 * cw + x0] * (1 - tx) + spread[y1 * cw + x1] * tx) * ty;
                even[y * width + x] = (byte)Math.Min(255, gray[y * width + x] * 255f / local);
            }
        }
        int threshold = Math.Min(Otsu(even), 200);
        for (int i = 0; i < even.Length; i++) even[i] = even[i] <= threshold ? (byte)0 : (byte)255;
        return FromGray(even, width, height);
    }

    internal static void SaveJpeg(Bitmap image, string path, float dpi)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using (var parameters = new EncoderParameters(1))
        using (var copy = (Bitmap)image.Clone()) {
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 88L);
            copy.SetResolution(dpi, dpi);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                copy.Save(file, codec, parameters);
                file.Flush(true);
            }
        }
    }
}

internal sealed partial class Shell
{
    // Windows Image Acquisition: the system's own scanner and camera dialog.
    // Returns the path of the acquired image, null when the person cancels,
    // or throws IOException("NoScanner") when no device or WIA is present.
    static List<string> AcquireFromDevice(IWin32Window owner, string folder)
    {
        Type type = Type.GetTypeFromProgID("WIA.CommonDialog");
        if (type == null) throw new IOException("NoScanner");
        object dialog, image = null;
        try { dialog = Activator.CreateInstance(type); }
        catch (COMException) { throw new IOException("NoScanner"); }
        try {
            const string png = "{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}";
            image = type.InvokeMember("ShowAcquireImage", BindingFlags.InvokeMethod, null, dialog,
                new object[] { 0, 1, 131072, png, true, true, true });
            // Cancelling raises 0x80210064 (handled below); an empty answer after a scan is a failure, not a cancel.
            if (image == null) throw new IOException("ScannerReturnedNothing");
            return SaveAcquired(image, folder);
        } catch (TargetInvocationException ex) {
            var com = ex.InnerException as COMException;
            if (com == null) throw;
            if ((uint)com.ErrorCode == 0x80210064) return null;              // the person cancelled
            if ((uint)com.ErrorCode == 0x80210015) throw new IOException("NoScanner");
            throw new IOException("ScannerFailed");                          // paper jam, offline, busy...
        } finally {
            if (image != null) Marshal.ReleaseComObject(image);
            Marshal.ReleaseComObject(dialog);
        }
    }

    // The device's own format is saved under its own extension first; the PNG request in the dialog is only a hint.
    internal static List<string> SaveAcquired(object image, string folder)
    {
        object extension = image.GetType().InvokeMember("FileExtension", BindingFlags.GetProperty, null, image, null);
        string suffix = "." + (Convert.ToString(extension) ?? "").TrimStart('.').ToLowerInvariant();
        if (suffix == ".") suffix = ".bmp";
        if (suffix.Length > 6 || suffix.Skip(1).Any(c => !char.IsLetterOrDigit(c))) throw new IOException("ScannerFailed");
        string native = Path.Combine(folder, "raw-" + Guid.NewGuid().ToString("N") + suffix);
        try {
            image.GetType().InvokeMember("SaveFile", BindingFlags.InvokeMethod, null, image, new object[] { native });
            return ScanImaging.ToPngPages(native, folder);
        } finally { try { File.Delete(native); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    string ScanMessage(string code) {
        switch (code) {
            case "ScannerReturnedNothing": return L("The scanner did not send a picture. Try again, or lower the resolution in the scanner dialog.");
            case "NoScanner": return L("No scanner or camera was found. Connect one and install its driver, or add image files.");
            case "CropTooSmall": return L("Select a larger area to crop.");
            case "NoPages": return L("Add at least one page.");
            case "TooManyPages": return L("A scan can have up to 500 pages.");
            case "ScannerFailed": return L("The scanner or camera reported a problem. Check the device and try again.");
            case "BadResolution": return L("A page has an unusable resolution.");
            case "Exists": return L("A file with that name already exists.");
            default: return BatchMessage(code);
        }
    }

    internal async Task OpenScan() {
        if (closing) return;
        var pages = new List<ScanPage>();
        string work = null;
        using (var box = Dialog(L("Mo Scan"))) {
            box.Name = "MoScan";
            box.FormBorderStyle = FormBorderStyle.Sizable;
            box.MinimumSize = new Size(820, 600);
            box.Size = new Size(1040, 740);
            box.KeyPreview = true;
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(8) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            root.Controls.Add(bar, 0, 0);
            root.SetColumnSpan(bar, 2);
            Func<string, string, Button> command = (name, text) => {
                var button = new Button { Name = name, Text = text, AutoSize = true, AccessibleName = text };
                bar.Controls.Add(button);
                return button;
            };
            var addFiles = command("scanAdd", L("Add images…"));
            var acquire = command("scanAcquire", L("From scanner or camera…"));
            var turnLeft = command("scanTurnLeft", L("Rotate left"));
            var turnRight = command("scanTurnRight", L("Rotate right"));
            var straighten = command("scanStraighten", L("Straighten"));
            var crop = command("scanCrop", L("Crop to selection"));
            var reset = command("scanReset", L("Undo changes to this page"));
            var mode = BatchChoice("scanMode", new[] { "original", "gray", "document" },
                new[] { L("Original colors"), L("Grayscale"), L("Document (black and white)") }, L("Page look"));
            mode.Width = 210;
            bar.Controls.Add(mode);
            var up = command("scanUp", L("Move up"));
            var down = command("scanDown", L("Move down"));
            var remove = command("scanRemove", L("Remove page"));

            var list = new ListBox { Name = "scanPages", Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = L("Pages"),
                AllowDrop = true, HorizontalScrollbar = true };
            root.Controls.Add(list, 0, 1);
            var preview = new PictureBox { Name = "scanPreview", Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom,
                BorderStyle = BorderStyle.FixedSingle, AccessibleName = L("Page preview"), BackColor = Color.FromArgb(96, 96, 96) };
            root.Controls.Add(preview, 1, 1);

            var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            root.Controls.Add(footer, 0, 2);
            root.SetColumnSpan(footer, 2);
            var searchable = new CheckBox { Name = "scanSearchable", Text = L("Make the PDF searchable (OCR)"), AutoSize = true,
                Checked = true, Margin = new Padding(3, 8, 3, 3) };
            var languages = BatchChoice("scanLanguages", new[] { "ara+eng", "ara", "eng" },
                new[] { L("Arabic and English"), L("Arabic"), L("English") }, L("Text language"));
            var save = new Button { Name = "scanSave", Text = L("Save PDF…"), AutoSize = true };
            var cancelJob = new Button { Name = "scanStop", Text = L("Stop"), AutoSize = true, Enabled = false };
            var close = new Button { Name = "cancel", Text = L("Close"), AutoSize = true, DialogResult = DialogResult.Cancel };
            var status = new Label { Name = "scanStatus", AutoSize = true, Margin = new Padding(12, 8, 3, 3),
                Text = L("Add images or scan pages. Drag the mouse over the preview to select an area to crop.") };
            footer.Controls.AddRange(new Control[] { searchable, languages, save, cancelJob, close, status });
            box.Controls.Add(root);
            box.CancelButton = close;

            Rectangle selection = Rectangle.Empty;  // in image pixels
            Point? dragStart = null;
            bool busy = false, syncing = false, unsaved = false;
            Func<ScanPage> current = () => list.SelectedIndex >= 0 && list.SelectedIndex < pages.Count ? pages[list.SelectedIndex] : null;
            Action refreshList = null, showPage = null, updateCommands = null;
            refreshList = () => {
                int keep = list.SelectedIndex;
                list.BeginUpdate();
                list.Items.Clear();
                for (int i = 0; i < pages.Count; i++)
                    list.Items.Add(String.Format(L("Page {0}"), i + 1) + " · " + pages[i].Name);
                list.EndUpdate();
                if (pages.Count > 0) list.SelectedIndex = Math.Max(0, Math.Min(pages.Count - 1, keep));
                else showPage();
                updateCommands();
            };
            showPage = () => {
                var old = preview.Image;
                var page = current();
                preview.Image = page == null ? null : ScanImaging.Enhance(page.Image, page.Mode);
                if (old != null) old.Dispose();
                selection = Rectangle.Empty;
                syncing = true;
                if (page != null) mode.SelectedIndex = Array.IndexOf(new[] { "original", "gray", "document" }, page.Mode);
                syncing = false;
                updateCommands();
            };
            updateCommands = () => {
                bool one = current() != null && !busy;
                foreach (Control c in new Control[] { turnLeft, turnRight, straighten, reset, mode, remove }) c.Enabled = one;
                crop.Enabled = one && !selection.IsEmpty;
                up.Enabled = one && list.SelectedIndex > 0;
                down.Enabled = one && list.SelectedIndex < pages.Count - 1;
                save.Enabled = pages.Count > 0 && !busy;
                addFiles.Enabled = acquire.Enabled = !busy;
                languages.Enabled = searchable.Checked && !busy;
                searchable.Enabled = !busy;
                cancelJob.Enabled = busy;
            };
            list.SelectedIndexChanged += delegate { showPage(); };
            searchable.CheckedChanged += delegate { updateCommands(); };

            Func<Func<Task>, Task> guarded = async action => {
                if (busy) return;
                busy = true;
                updateCommands();
                try { await action(); }
                catch (Exception ex) {
                    bool known = ex is IOException || ex is ArgumentException || ex.Data.Contains("detail");
                    status.Text = known ? ScanMessage(BatchDetail(ex)) : L("The page could not be processed.") + " (" + ex.GetType().Name + ")";
                } finally { busy = false; updateCommands(); }
            };
            Func<IEnumerable<string>, Task> addPaths = async paths => {
                int added = 0, failed = 0;
                string problem = null;
                foreach (var path in paths) {
                    if (pages.Count >= ScanImaging.MaxPages) { problem = "TooManyPages"; break; }
                    try {
                        string file = path;
                        var page = await Task.Run(() => ScanImaging.Load(file));
                        pages.Add(page);
                        unsaved = true;
                        added++;
                    } catch (IOException ex) { failed++; problem = ex.Message; }
                    status.Text = String.Format(L("Adding pages: {0} added."), added);
                }
                refreshList();
                if (added > 0) list.SelectedIndex = pages.Count - 1;
                status.Text = failed > 0 || problem != null
                    ? String.Format(L("{0} pages added, {1} not added: {2}"), added, failed, ScanMessage(problem ?? "UnreadableImage"))
                    : String.Format(L("{0} pages added."), added);
            };
            addFiles.Click += async delegate {
                using (var pick = new OpenFileDialog { Title = L("Add images…"), Multiselect = true,
                    Filter = L("Images") + " (*.jpg; *.jpeg; *.png)|*.jpg;*.jpeg;*.png" }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    await guarded(() => addPaths(pick.FileNames));
                }
            };
            list.DragEnter += (s, e) => { e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) && !busy ? DragDropEffects.Copy : DragDropEffects.None; };
            list.DragDrop += async (s, e) => {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null) await guarded(() => addPaths(files.Where(f =>
                    new[] { ".jpg", ".jpeg", ".png" }.Contains(Path.GetExtension(f).ToLowerInvariant()))));
            };
            acquire.Click += async delegate {
                await guarded(async () => {
                    if (work == null) work = PrivateScanFolder();
                    var scanned = AcquireFromDevice(box, work);
                    if (scanned == null) { status.Text = L("Scanning was cancelled."); return; }
                    await addPaths(scanned);
                });
            };
            Func<Func<ScanPage, Bitmap>, Task> change = async transform => {
                var page = current();
                if (page == null) return;
                await guarded(async () => {
                    var next = await Task.Run(() => transform(page));
                    var old = page.Image;
                    page.Image = next;
                    unsaved = true;
                    old.Dispose();
                    showPage();
                });
            };
            turnLeft.Click += async delegate { await change(p => ScanImaging.Turn(p.Image, false)); };
            turnRight.Click += async delegate { await change(p => ScanImaging.Turn(p.Image, true)); };
            straighten.Click += async delegate {
                double skew = 0;
                await change(p => { skew = ScanImaging.Skew(p.Image); return skew == 0 ? (Bitmap)p.Image.Clone() : ScanImaging.Rotate(p.Image, -skew); });
                status.Text = skew == 0 ? L("The page is already straight.") : String.Format(L("Straightened by {0}°."), skew.ToString("0.0#"));
            };
            crop.Click += async delegate {
                var area = selection;
                await change(p => ScanImaging.Crop(p.Image, area));
            };
            reset.Click += async delegate { await change(p => ScanImaging.Flat(p.Original)); };
            mode.SelectedIndexChanged += delegate {
                var page = current();
                if (page == null || syncing) return;
                unsaved = true;
                page.Mode = BatchKey(mode);
                showPage();
            };
            Action<int> move = offset => {
                int index = list.SelectedIndex, target = index + offset;
                if (index < 0 || target < 0 || target >= pages.Count) return;
                var page = pages[index];
                pages.RemoveAt(index);
                pages.Insert(target, page);
                unsaved = true;
                refreshList();
                list.SelectedIndex = target;
            };
            up.Click += delegate { move(-1); };
            down.Click += delegate { move(1); };
            remove.Click += delegate {
                var page = current();
                if (page == null) return;
                pages.Remove(page);
                unsaved = true;
                page.Image.Dispose();
                page.Original.Dispose();
                refreshList();
            };
            box.KeyDown += (s, e) => {
                if (!list.Focused || busy) return;
                if (e.Control && e.KeyCode == Keys.Up) { move(-1); e.Handled = true; }
                else if (e.Control && e.KeyCode == Keys.Down) { move(1); e.Handled = true; }
                else if (e.KeyCode == Keys.Delete) { remove.PerformClick(); e.Handled = true; }
            };

            // Crop selection: preview coordinates map to image pixels through the zoom.
            Func<Point, Point> toImage = point => {
                var image = preview.Image;
                if (image == null) return Point.Empty;
                float scale = Math.Min((float)preview.ClientSize.Width / image.Width, (float)preview.ClientSize.Height / image.Height);
                float left = (preview.ClientSize.Width - image.Width * scale) / 2, top = (preview.ClientSize.Height - image.Height * scale) / 2;
                return new Point((int)Math.Max(0, Math.Min(image.Width, (point.X - left) / scale)),
                    (int)Math.Max(0, Math.Min(image.Height, (point.Y - top) / scale)));
            };
            Func<Rectangle, Rectangle> toPreview = area => {
                var image = preview.Image;
                float scale = Math.Min((float)preview.ClientSize.Width / image.Width, (float)preview.ClientSize.Height / image.Height);
                float left = (preview.ClientSize.Width - image.Width * scale) / 2, top = (preview.ClientSize.Height - image.Height * scale) / 2;
                return Rectangle.Round(new RectangleF(left + area.X * scale, top + area.Y * scale, area.Width * scale, area.Height * scale));
            };
            preview.MouseDown += (s, e) => { if (e.Button == MouseButtons.Left && preview.Image != null && !busy) { dragStart = toImage(e.Location); selection = Rectangle.Empty; preview.Invalidate(); } };
            preview.MouseMove += (s, e) => {
                if (dragStart == null) return;
                var end = toImage(e.Location);
                var start = dragStart.Value;
                selection = Rectangle.FromLTRB(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Max(start.X, end.X), Math.Max(start.Y, end.Y));
                preview.Invalidate();
            };
            preview.MouseUp += (s, e) => { dragStart = null; updateCommands(); };
            preview.Paint += (s, e) => {
                if (selection.IsEmpty || preview.Image == null) return;
                using (var pen = new Pen(Color.DodgerBlue, 2) { DashStyle = DashStyle.Dash }) e.Graphics.DrawRectangle(pen, toPreview(selection));
            };

            System.Threading.CancellationTokenSource saving = null;
            cancelJob.Click += async delegate {
                if (saving != null) saving.Cancel();
                try { await BatchWorker.Call(new { cmd = "cancel" }); } catch (Exception) { }
            };
            save.Click += async delegate {
                if (pages.Count == 0) { status.Text = ScanMessage("NoPages"); return; }
                string destination;
                using (var pick = new SaveFileDialog { Title = L("Save PDF…"), Filter = "PDF (*.pdf)|*.pdf", FileName = L("Scan") + ".pdf",
                    OverwritePrompt = true, AddExtension = true, DefaultExt = "pdf" }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    destination = Path.GetFullPath(pick.FileName);
                }
                await guarded(async () => {
                    saving = new System.Threading.CancellationTokenSource();
                    var token = saving.Token;
                    if (work == null) work = PrivateScanFolder();
                    string batch = Path.Combine(work, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(batch);
                    var request = new List<Dictionary<string, object>>();
                    try {
                        for (int i = 0; i < pages.Count; i++) {
                            token.ThrowIfCancellationRequested();
                            status.Text = String.Format(L("Preparing page {0} of {1}…"), i + 1, pages.Count);
                            var page = pages[i];
                            string file = Path.Combine(batch, (i + 1).ToString("D4") + ".jpg");
                            await Task.Run(() => { using (var look = ScanImaging.Enhance(page.Image, page.Mode)) ScanImaging.SaveJpeg(look, file, page.Dpi); });
                            request.Add(new Dictionary<string, object> { { "path", file }, { "dpi", page.Dpi } });
                        }
                        string part = Path.Combine(Path.GetDirectoryName(destination), "." + Guid.NewGuid().ToString("N") + ".mo-scan");
                        try {
                            await BatchWorker.Call(new Dictionary<string, object> { { "cmd", "scan_pdf" }, { "pages", request }, { "target", part },
                                { "languages", searchable.Checked ? BatchKey(languages) : null } });
                            Dictionary<string, object> reply;
                            while (true) {
                                await Task.Delay(250);
                                reply = await BatchWorker.Call(new { cmd = "status" });
                                if ((string)reply["state"] != "running") break;
                                if (reply["total"] is int && (int)reply["total"] > 0)
                                    status.Text = String.Format(searchable.Checked ? L("Recognizing text: page {0} of {1}…") : L("Writing page {0} of {1}…"),
                                        reply["done"], reply["total"]);
                            }
                            string state = (string)reply["state"];
                            if (state == "cancelled") { status.Text = L("Stopped. No file was saved."); return; }
                            if (state != "done") throw new IOException(reply["error"] as string ?? "OcrFailed");
                            if (File.Exists(destination)) File.Replace(part, destination, null);
                            else File.Move(part, destination);
                        } finally {
                            try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                        }
                        unsaved = false;
                        status.Text = String.Format(L("Saved {0} pages to {1}."), pages.Count, Path.GetFileName(destination));
                    } catch (OperationCanceledException) {
                        status.Text = L("Stopped. No file was saved.");
                    } finally {
                        try { Directory.Delete(batch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                        saving = null;
                    }
                });
            };
            box.FormClosing += (s, e) => {
                if (busy) { e.Cancel = true; status.Text = L("Stop the current task first."); return; }
                if (unsaved && pages.Count > 0 && e.CloseReason == CloseReason.UserClosing &&
                    WorkspacePrompt("scanDiscard", L("Mo Scan"), "Close Mo Scan? Changes that were not saved as a PDF are discarded.", "Close", null) != DialogResult.Yes)
                    e.Cancel = true;
            };
            refreshList();
            Colorize(box);
            box.ShowDialog(this);
            if (preview.Image != null) preview.Image.Dispose();
        }
        foreach (var page in pages) { page.Image.Dispose(); page.Original.Dispose(); }
        if (work != null) try { Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static string PrivateScanFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "modocs-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
