using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Media.Imaging;

// R13 Mo Batch image conversion. batch_engine.py plans the names and
// conflicts; this runs the planned copies with Mo Image's safe decoder.
// Originals are only read. Each copy is written to a hidden .part file,
// flushed, then published under its planned name only if that name is still
// free. The journal lets batch_worker.py remove partial files after a crash.
internal sealed class ImageBatchOptions
{
    internal int MaxWidth, MaxHeight;
    internal string Output = "keep";
    internal int Quality = 85;
    internal string Watermark = "";
    internal string Position = "end";
    internal int Opacity = 40;
    internal bool KeepDate = true;
    internal string OnError = "skip";
}

internal sealed class ImageBatchRun
{
    readonly string id, journalPath;
    readonly List<Dictionary<string, object>> items;
    readonly ImageBatchOptions options;
    readonly List<Dictionary<string, object>> outcomes = new List<Dictionary<string, object>>();
    readonly object gate = new object();
    readonly ManualResetEventSlim running = new ManualResetEventSlim(true);
    volatile bool cancelled;
    volatile string state = "running";
    string error;
    int done;
    Stream journal;
    internal Task Task { get; private set; }

    internal ImageBatchRun(string planId, IEnumerable<Dictionary<string, object>> planItems, ImageBatchOptions options, string journalFolder)
    {
        id = planId;
        items = planItems.Where(i => (string)i["status"] == "ok").ToList();
        this.options = options;
        Directory.CreateDirectory(journalFolder);
        journalPath = Path.Combine(journalFolder, "journal-" + planId + ".jsonl");
    }

    internal void Start() { Task = Task.Run((Action)Work); }
    internal void Pause() { if (state == "running") { state = "paused"; running.Reset(); } }
    internal void Resume() { if (state == "paused") { state = "running"; running.Set(); } }
    internal void Cancel() { cancelled = true; running.Set(); }

    internal Dictionary<string, object> Status()
    {
        lock (gate) {
            int succeeded = outcomes.Count(o => (string)o["outcome"] == "done");
            var status = new Dictionary<string, object> {
                { "job", "run" }, { "state", state }, { "done", done }, { "total", items.Count }, { "error", error },
                { "succeeded", succeeded }, { "failed", outcomes.Count - succeeded } };
            if (state != "running" && state != "paused") status["outcomes"] = outcomes.ToList();
            return status;
        }
    }

    void Record(Dictionary<string, object> entry)
    {
        byte[] line = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(entry) + "\n");
        journal.Write(line, 0, line.Length);
        var file = journal as FileStream;
        if (file != null) file.Flush(true);
    }

    void Work()
    {
        string final = "done";
        try {
            using (journal = new FileStream(journalPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) {
                Record(new Dictionary<string, object> { { "begin", true }, { "mode", "copy" }, { "kind", "images" }, { "id", id } });
                for (int index = 0; index < items.Count; index++) {
                    running.Wait();
                    if (cancelled) { final = "cancelled"; break; }
                    var item = items[index];
                    string failure = null;
                    int attempts = options.OnError == "retry" ? 3 : 1;
                    for (int attempt = 0; attempt < attempts; attempt++) {
                        failure = Convert(item, index);
                        if (failure == null || failure == "Exists" || failure == "DiskFull") break;
                    }
                    lock (gate) {
                        outcomes.Add(new Dictionary<string, object> { { "source", item["source"] }, { "target", item["target"] },
                            { "outcome", failure == null ? "done" : "failed" }, { "error", failure } });
                        done++;
                    }
                    if (failure == "DiskFull") { error = "DiskFull"; final = "failed"; break; }
                    if (failure != null && options.OnError == "stop") { error = "StoppedOnError"; final = "failed"; break; }
                }
                Record(new Dictionary<string, object> { { "end", true } });
            }
            File.Delete(journalPath);
        } catch (Exception ex) {
            error = Code(ex);
            final = "failed";
        }
        state = final;
    }

    string Convert(Dictionary<string, object> item, int index)
    {
        string source = (string)item["source"], target = (string)item["target"];
        string folder = Path.GetDirectoryName(target);
        string part = Path.Combine(folder, ".mo-batch-" + id + "-" + index + ".part");
        try {
            Directory.CreateDirectory(folder);
            Record(new Dictionary<string, object> { { "part", part } });
            int orientation = Orientation(source);
            using (var original = ImageViewer.LoadBitmap(source, true)) {
                Orient(original, orientation);
                bool jpeg = options.Output == "jpeg" || (options.Output == "keep" &&
                    (target.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)));
                using (var result = Transform(original, jpeg))
                using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    Encode(result, file, jpeg);
                    file.Flush(true);
                }
            }
            if (options.KeepDate) File.SetLastWriteTimeUtc(part, File.GetLastWriteTimeUtc(source));
            if (File.Exists(target) || Directory.Exists(target)) return "Exists";
            File.Move(part, target);
            return null;
        } catch (Exception ex) {
            return File.Exists(target) && !File.Exists(part) ? null : Code(ex);
        } finally {
            try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static string Code(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return "AccessDenied";
        int code = ex.HResult & 0xFFFF;
        if (code == 0x70 || code == 0x27) return "DiskFull";
        if (code == 0x50 || code == 0xB7) return "Exists";
        if (ex is IOException && new[] { "UnsupportedImage", "ImageTooLarge", "ImageMemoryPressure", "LocalImageRequired",
            "RedirectedImage", "UnsupportedImagePath" }.Contains(ex.Message)) return ex.Message;
        if (ex is FileNotFoundException || ex is DirectoryNotFoundException) return "SourceMissing";
        return "UnreadableImage";
    }

    // Phone cameras store rotation in EXIF. The copy drops all metadata, so
    // the rotation is applied to the pixels first.
    static int Orientation(string path)
    {
        try {
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
                if (!(decoder is JpegBitmapDecoder)) return 1;
                var metadata = decoder.Frames[0].Metadata as BitmapMetadata;
                object value = metadata == null ? null : metadata.GetQuery("/app1/ifd/{ushort=274}");
                return value is ushort ? (ushort)value : 1;
            }
        } catch (Exception) { return 1; }
    }

    static void Orient(Bitmap image, int orientation)
    {
        switch (orientation) {
            case 2: image.RotateFlip(RotateFlipType.RotateNoneFlipX); break;
            case 3: image.RotateFlip(RotateFlipType.Rotate180FlipNone); break;
            case 4: image.RotateFlip(RotateFlipType.RotateNoneFlipY); break;
            case 5: image.RotateFlip(RotateFlipType.Rotate90FlipX); break;
            case 6: image.RotateFlip(RotateFlipType.Rotate90FlipNone); break;
            case 7: image.RotateFlip(RotateFlipType.Rotate270FlipX); break;
            case 8: image.RotateFlip(RotateFlipType.Rotate270FlipNone); break;
        }
    }

    internal static Size Fit(Size size, int maxWidth, int maxHeight)
    {
        double scale = 1;
        if (maxWidth > 0 && size.Width > maxWidth) scale = Math.Min(scale, (double)maxWidth / size.Width);
        if (maxHeight > 0 && size.Height > maxHeight) scale = Math.Min(scale, (double)maxHeight / size.Height);
        return new Size(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
    }

    Bitmap Transform(Bitmap original, bool jpeg)
    {
        var size = Fit(original.Size, options.MaxWidth, options.MaxHeight);
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        try {
            using (var g = Graphics.FromImage(result))
            using (var wrap = new ImageAttributes()) {
                g.Clear(jpeg ? Color.White : Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                wrap.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(original, new Rectangle(Point.Empty, size), 0, 0, original.Width, original.Height, GraphicsUnit.Pixel, wrap);
                string text = (options.Watermark ?? "").Trim();
                if (text.Length > 0) Stamp(g, size, text);
            }
            return result;
        } catch { result.Dispose(); throw; }
    }

    void Stamp(Graphics g, Size size, string text)
    {
        bool rtl = text.Any(c => (c >= 0x0590 && c <= 0x08FF) || (c >= 0xFB1D && c <= 0xFEFC));
        float em = Math.Max(10f, Math.Min(size.Width, size.Height) * 0.05f);
        float margin = em * 0.6f;
        int alpha = Math.Max(10, Math.Min(100, options.Opacity)) * 255 / 100;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using (var font = new Font("Segoe UI", em, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var format = new StringFormat(StringFormat.GenericTypographic)) {
            if (rtl) format.FormatFlags |= StringFormatFlags.DirectionRightToLeft;
            var box = g.MeasureString(text, font, Math.Max(1, (int)(size.Width - 2 * margin)), format);
            float x, y = size.Height - box.Height - margin;
            // "end" follows the text direction: bottom right for English, bottom left for Arabic.
            if (options.Position == "center") { x = (size.Width - box.Width) / 2; y = (size.Height - box.Height) / 2; }
            else if ((options.Position == "end") != rtl) x = size.Width - box.Width - margin;
            else x = margin;
            var area = new RectangleF(x, y, box.Width + 1, box.Height + 1);
            using (var shadow = new SolidBrush(Color.FromArgb(alpha / 2, Color.Black)))
            using (var ink = new SolidBrush(Color.FromArgb(alpha, Color.White))) {
                float offset = Math.Max(1f, em / 18f);
                g.DrawString(text, font, shadow, new RectangleF(area.X + offset, area.Y + offset, area.Width, area.Height), format);
                g.DrawString(text, font, ink, area, format);
            }
        }
    }

    void Encode(Bitmap image, Stream file, bool jpeg)
    {
        if (!jpeg) { image.Save(file, ImageFormat.Png); return; }
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using (var flat = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb))
        using (var parameters = new EncoderParameters(1)) {
            using (var g = Graphics.FromImage(flat)) { g.Clear(Color.White); g.DrawImageUnscaled(image, 0, 0); }
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Max(1, Math.Min(100, options.Quality)));
            flat.Save(file, codec, parameters);
        }
    }
}
