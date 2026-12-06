using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// R13 Mo Batch: plan, preview and run bounded file operations through
// batch_worker.py. Nothing changes on disk before the person runs a preview.
internal sealed partial class Shell
{
    static readonly string batchJournal = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoDocs", "Batch");
    EditorBridge batchWorker;
    bool batchRecovered;

    internal EditorBridge BatchWorker {
        get { if (batchWorker == null) batchWorker = new EditorBridge("batch_worker.py"); return batchWorker; }
    }

    internal static string BatchJournal { get { return batchJournal; } }

    internal static string BatchDetail(Exception ex) {
        return ex.Data.Contains("detail") ? (string)ex.Data["detail"] : ex.Message;
    }

    string BatchMessage(string code) {
        switch (code) {
            case "SourceNotFolder": return L("Choose an existing folder.");
            case "DestinationRequired": return L("Choose a destination folder.");
            case "DestinationInsideSource": return L("The destination cannot be inside the source folder.");
            case "TooManyFiles": return L("More than 20,000 files. Narrow the selection.");
            case "UnknownToken": return L("The name pattern contains an unknown field.");
            case "PlanChanged": case "PlanBlocked": return L("Preview again before running.");
            case "Busy": return L("Another batch is running.");
            case "ChangedSinceRun": return L("Files changed since that run, so it cannot be undone.");
            case "NothingToUndo": return L("No recent run to undo.");
            case "AccessDenied": return L("Access denied.");
            case "DiskFull": return L("The disk is full. No file was left half-written.");
            case "StoppedOnError": return L("Stopped at the first error.");
            case "UndoIncomplete": return L("Some files could not be restored.");
            case "Exists": return L("Name already used");
            case "UnsupportedImage": return L("Only single-frame JPEG and PNG images are supported.");
            case "ImageTooLarge": return L("The image is larger than 24 megapixels or 100 MB.");
            case "ImageMemoryPressure": return L("Not enough free memory for this image.");
            case "UnreadableImage": return L("The image could not be read.");
            case "SourceMissing": return L("The file was moved or deleted.");
            case "ConversionFailed": return L("The file could not be converted.");
            case "PasswordProtected": return L("Password-protected PDF left unchanged.");
            case "SignedPdf": return L("Digitally signed PDF left unchanged.");
            case "UnreadablePdf": return L("The PDF could not be read.");
            case "PdfTooLarge": return L("PDFs larger than 200 MB are not processed in batches.");
            case "NoTextInPdf": return L("No text found. Scanned pages are images: make them searchable first with Make scans searchable (OCR).");
            case "CopyingNotAllowed": return L("The PDF's author does not allow copying its text.");
            case "TooManyPages": return L("PDFs with more than 5,000 pages are not processed in batches.");
            case "TextTooLarge": return L("The text is too long for one file.");
            case "OcrMissing": return L("The text recognition engine is missing from this copy of MoDocs. Reinstall MoDocs.");
            case "OcrFailed": return L("Text recognition could not read this file.");
            case "OcrTimedOut": return L("Text recognition took too long on one page and was stopped.");
            case "PageTooLarge": return L("A page is too large to recognize.");
            case "BadLanguage": return L("Choose Arabic, English or both.");
            case "NothingToDo": return L("Choose at least one option.");
            case "ConversionRunsInShell": return L("Preview again before running.");
            case "Encrypted": return L("Password-protected archives are left unchanged.");
            case "UnreadableArchive": return L("The archive could not be read.");
            case "EmptyArchive": return L("The archive has no files.");
            case "UnsafeEntries": return L("The archive has names or links that cannot be carried over safely, so it was left unchanged.");
            case "BadName": return L("The file name cannot be stored safely in an archive.");
            case "ArchiveLibraryMissing": return L("The archive component is missing. Reinstall MoDocs.");
            case "TooManyEntries": return L("The archive has more than 100,000 entries.");
            case "TooExpanded": return L("Stopped: the archive expands far beyond its size, which is how archive bombs work.");
            case "TooLarge": return L("Stopped: the extracted files would be too large.");
            case "VerifyFailed": return L("The new archive did not read back correctly, so the original was kept.");
            case "LocalImageRequired": case "RedirectedImage": case "UnsupportedImagePath": return L("Only images on a local drive are supported.");
            default: return L("The batch could not be completed.") + " (" + code + ")";
        }
    }

    string BatchStatus(string status, string problem) {
        if (status == "ok") return L("Ready");
        if (status == "unchanged") return L("No change");
        switch (problem) {
            case "Exists": return L("Name already used");
            case "ReservedName": return L("Reserved Windows name");
            case "InvalidCharacter": return L("Character not allowed");
            case "TrailingDotOrSpace": return L("Ends with a dot or space");
            case "TooLong": return L("Name too long");
            case "PathTooLong": return L("Path too long");
            default: return L("Not allowed");
        }
    }

    // Roll back or clean up a run interrupted by a crash or power loss.
    internal async Task<string> RecoverBatch() {
        if (batchRecovered) return null;
        batchRecovered = true;
        var reply = await BatchWorker.Call(new { cmd = "recover", journal = batchJournal });
        int rolled = ((IEnumerable)reply["results"]).Cast<Dictionary<string, object>>()
            .Count(r => (string)r["action"] == "rolled_back");
        return rolled > 0 ? L("An interrupted batch was found and its files were restored.") : null;
    }

    // Office files go through the saved-file export service, which stages the
    // input and publishes the PDF create-only.
    async Task<string> OfficeToPdf(BatchRun run, Dictionary<string, object> item, int index) {
        string target = (string)item["target"];
        Directory.CreateDirectory(Path.GetDirectoryName(target));
        if (File.Exists(target) || Directory.Exists(target)) return "Exists";
        string state = await ExportFile((string)item["source"], target);
        return state == "completed" ? null : state == "cancelled" ? "Cancelled" : state == "busy" ? "Busy" : "ConversionFailed";
    }

    async void CancelExport() {
        if (exportResult == null) return;
        try { await exports.Call(new { cmd = "cancel" }); } catch (Exception ex) { Error(ex); }
    }

    static ComboBox BatchChoice(string name, string[] keys, string[] labels, string accessible) {
        var box = new ComboBox { Name = name, DropDownStyle = ComboBoxStyle.DropDownList, Width = 210,
            AccessibleName = accessible, Tag = keys };
        box.Items.AddRange(labels);
        box.SelectedIndex = 0;
        return box;
    }

    static string BatchKey(ComboBox box) { return ((string[])box.Tag)[box.SelectedIndex]; }

    static string[] Patterns(string text) {
        return text.Split(new[] { ';', '،', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
    }

    internal async Task OpenBatch() {
        if (closing) return;
        string recovered = null;
        try { recovered = await RecoverBatch(); } catch (Exception ex) { Error(ex); }
        using (var box = Dialog(L("Mo Batch"))) {
            box.Name = "MoBatch";
            box.FormBorderStyle = FormBorderStyle.Sizable;
            box.MinimumSize = new Size(760, 640);
            box.Size = new Size(900, 720);
            var tip = new ToolTip();
            var form = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(10) };
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            Func<string, Label> caption = text => new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 7, 3, 3) };
            Func<string, string, TextBox> field = (name, accessible) => new TextBox { Name = name, Dock = DockStyle.Fill, AccessibleName = accessible };
            Action<Control, Control, Control, Control> row = (a, b, c, d) => {
                int r = form.RowCount++;
                if (a != null) form.Controls.Add(a, 0, r);
                if (b != null) form.Controls.Add(b, 1, r);
                if (c != null) form.Controls.Add(c, 2, r);
                if (d != null) form.Controls.Add(d, 3, r);
            };
            Func<TextBox, string, Button> browse = (target, title) => {
                var button = new Button { Text = L("Browse…"), AutoSize = true, AccessibleName = title };
                button.Click += delegate {
                    using (var pick = new FolderBrowserDialog { Description = title, SelectedPath = target.Text })
                        if (pick.ShowDialog(box) == DialogResult.OK) target.Text = pick.SelectedPath;
                };
                return button;
            };

            var source = field("batchSource", L("Folder"));
            var sourceBrowse = browse(source, L("Choose the folder to process"));
            sourceBrowse.Name = "batchBrowse";
            row(caption(L("Folder")), source, sourceBrowse, null);
            var recursive = new CheckBox { Name = "batchRecursive", Text = L("Include subfolders"), AutoSize = true };
            var include = field("batchInclude", L("Only files matching"));
            var exclude = field("batchExclude", L("Skip files matching"));
            tip.SetToolTip(include, L("For example *.jpg; *.png. Leave empty for all files."));
            row(caption(L("Only files matching")), include, caption(L("Skip files matching")), exclude);
            row(null, recursive, null, null);

            var operation = BatchChoice("batchOperation", new[] { "rename", "organize", "duplicates", "images", "documents", "pdfs", "texts", "scans" },
                new[] { L("Rename files"), L("Organize into folders"), L("Find duplicate files"), L("Convert images"),
                    L("Office files to PDF"), L("Clean or compress PDFs"), L("Extract text from PDFs"),
                    L("Make scans searchable (OCR)") }, L("Operation"));
            var sort = BatchChoice("batchSort", new[] { "name", "date", "size", "type" },
                new[] { L("Name"), L("Date modified"), L("Size"), L("Type") }, L("Order"));
            var descending = new CheckBox { Name = "batchDescending", Text = L("Descending"), AutoSize = true };
            row(caption(L("Operation")), operation, caption(L("Order")), sort);
            row(null, null, null, descending);

            var template = field("batchTemplate", L("Name pattern"));
            template.Text = "{name}";
            tip.SetToolTip(template, L("Fields: {name} original name, {n} number, {date} date modified, {parent} folder name, {ext} extension."));
            var prefix = field("batchPrefix", L("Add before"));
            var suffix = field("batchSuffix", L("Add after"));
            var find = field("batchFind", L("Find"));
            var replace = field("batchReplace", L("Replace with"));
            var start = new NumericUpDown { Name = "batchStart", Minimum = 0, Maximum = 999999, Value = 1, Width = 90, AccessibleName = L("Start at") };
            var step = new NumericUpDown { Name = "batchStep", Minimum = 1, Maximum = 1000, Value = 1, Width = 90, AccessibleName = L("Step") };
            var pad = new NumericUpDown { Name = "batchPad", Minimum = 0, Maximum = 8, Value = 3, Width = 90, AccessibleName = L("Digits") };
            var digits = BatchChoice("batchDigits", new[] { "western", "arabic", "latin", "arabic-letters" },
                new[] { "1 2 3", "١ ٢ ٣", "a b c", "ا ب ت" }, L("Numerals"));
            var letterCase = BatchChoice("batchCase", new[] { "keep", "lower", "upper" },
                new[] { L("Keep letter case"), L("lowercase"), L("UPPERCASE") }, L("Letter case"));
            var renameRows = new List<Control>();
            Action<Control, Control, Control, Control> optionRow = (a, b, c, d) => {
                row(a, b, c, d);
                foreach (var control in new[] { a, b, c, d }) if (control != null) renameRows.Add(control);
            };
            optionRow(caption(L("Name pattern")), template, caption(L("Letter case")), letterCase);
            optionRow(caption(L("Add before")), prefix, caption(L("Add after")), suffix);
            optionRow(caption(L("Find")), find, caption(L("Replace with")), replace);
            optionRow(caption(L("Start at")), start, caption(L("Step")), step);
            optionRow(caption(L("Digits")), pad, caption(L("Numerals")), digits);
            var by = BatchChoice("batchBy", new[] { "type", "date", "size" },
                new[] { L("By type"), L("By year and month"), L("By size") }, L("Organize"));
            var byCaption = caption(L("Organize"));
            row(byCaption, by, null, null);

            var imageRows = new List<Control>();
            Action<Control, Control, Control, Control> imageRow = (a, b, c, d) => {
                row(a, b, c, d);
                foreach (var control in new[] { a, b, c, d }) if (control != null) imageRows.Add(control);
            };
            var maxWidth = new NumericUpDown { Name = "batchMaxWidth", Minimum = 0, Maximum = 20000, Value = 1920, Width = 90, AccessibleName = L("Maximum width") };
            var maxHeight = new NumericUpDown { Name = "batchMaxHeight", Minimum = 0, Maximum = 20000, Value = 1920, Width = 90, AccessibleName = L("Maximum height") };
            tip.SetToolTip(maxWidth, L("0 keeps the size. Images are never enlarged."));
            var format = BatchChoice("batchFormat", new[] { "keep", "jpeg", "png" },
                new[] { L("Keep the format"), "JPEG", "PNG" }, L("Format"));
            var quality = new NumericUpDown { Name = "batchQuality", Minimum = 1, Maximum = 100, Value = 85, Width = 90, AccessibleName = L("JPEG quality") };
            var watermark = field("batchWatermark", L("Watermark text"));
            var position = BatchChoice("batchPosition", new[] { "end", "start", "center" },
                new[] { L("Corner at the end of the text"), L("Corner at the start of the text"), L("Center") }, L("Watermark position"));
            var opacity = new NumericUpDown { Name = "batchOpacity", Minimum = 10, Maximum = 100, Value = 40, Width = 90, AccessibleName = L("Opacity %") };
            var keepDate = new CheckBox { Name = "batchKeepDate", Text = L("Keep the date modified"), AutoSize = true, Checked = true };
            var metadataNote = new Label { Text = L("Copies never carry location, camera or other metadata. Phone photos are turned upright first."),
                AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 6, 3, 3) };
            imageRow(caption(L("Maximum width")), maxWidth, caption(L("Maximum height")), maxHeight);
            imageRow(caption(L("Format")), format, caption(L("JPEG quality")), quality);
            imageRow(caption(L("Watermark text")), watermark, caption(L("Watermark position")), position);
            imageRow(caption(L("Opacity %")), opacity, null, keepDate);
            imageRow(null, metadataNote, null, null);

            var pdfRows = new List<Control>();
            var pdfMetadata = new CheckBox { Name = "batchPdfMetadata", Text = L("Remove author and other metadata"), AutoSize = true, Checked = true };
            var pdfAttachments = new CheckBox { Name = "batchPdfAttachments", Text = L("Remove attached files"), AutoSize = true };
            var pdfScripts = new CheckBox { Name = "batchPdfScripts", Text = L("Remove scripts and automatic actions"), AutoSize = true };
            var pdfCompress = new CheckBox { Name = "batchPdfCompress", Text = L("Compress (never larger than the original)"), AutoSize = true };
            var pdfNote = new Label { Text = L("Password-protected and digitally signed PDFs are left unchanged so their protection and signatures stay valid."),
                AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 6, 3, 3) };
            row(null, pdfMetadata, null, pdfAttachments);
            row(null, pdfScripts, null, pdfCompress);
            row(null, pdfNote, null, null);
            pdfRows.AddRange(new Control[] { pdfMetadata, pdfAttachments, pdfScripts, pdfCompress, pdfNote });

            var pageMarks = new CheckBox { Name = "batchPageMarks", Text = L("Mark where each page starts"), AutoSize = true };
            var textNote = new Label { Text = L("Each PDF becomes a UTF-8 text file in reading order. Scanned pages have no text and are reported, not copied empty."),
                AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 6, 3, 3) };
            row(null, pageMarks, null, null);
            row(null, textNote, null, null);
            var textRows = new Control[] { pageMarks, textNote };

            var ocrLanguages = BatchChoice("batchOcrLanguages", new[] { "ara+eng", "ara", "eng" },
                new[] { L("Arabic and English"), L("Arabic"), L("English") }, L("Text language"));
            var ocrForce = new CheckBox { Name = "batchOcrForce", Text = L("Also recognize pages that already have text"), AutoSize = true };
            var ocrNote = new Label { Text = L("Recognition runs on this computer. Each scan or photo becomes a PDF with selectable, searchable text over the unchanged page. Results are not perfect; check important text."),
                AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 6, 3, 3) };
            var ocrCaption = caption(L("Text language"));
            row(ocrCaption, ocrLanguages, null, ocrForce);
            row(null, ocrNote, null, null);
            var ocrRows = new Control[] { ocrCaption, ocrLanguages, ocrForce, ocrNote };

            var copy = new RadioButton { Name = "batchCopy", Text = L("Copy results to another folder"), AutoSize = true, Checked = true };
            var inPlace = new RadioButton { Name = "batchInPlace", Text = L("Rename or move the original files"), AutoSize = true };
            var destination = field("batchDestination", L("Destination folder"));
            var destinationBrowse = browse(destination, L("Choose the destination folder"));
            destinationBrowse.Name = "batchDestinationBrowse";
            row(null, copy, null, inPlace);
            row(caption(L("Destination folder")), destination, destinationBrowse, null);
            var collision = BatchChoice("batchCollision", new[] { "suffix", "skip", "stop" },
                new[] { L("Add a number"), L("Skip the file"), L("Stop before running") }, L("If the name is taken"));
            var errors = BatchChoice("batchErrors", new[] { "stop", "skip", "retry" },
                new[] { L("Stop"), L("Skip the file"), L("Retry, then skip") }, L("If a file fails"));
            row(caption(L("If the name is taken")), collision, caption(L("If a file fails")), errors);

            var preview = new ListView { Name = "batchPreview", Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
                VirtualMode = true, VirtualListSize = 0, AccessibleName = L("Preview"), RightToLeftLayout = arabic };
            preview.Columns.Add(L("File"), 300);
            preview.Columns.Add(L("Result"), 300);
            preview.Columns.Add(L("Status"), 160);
            var rows = new List<string[]>();
            preview.RetrieveVirtualItem += (s, e) => { e.Item = new ListViewItem(rows[e.ItemIndex]); };

            var summary = new Label { Name = "batchSummary", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 4, 10, 4),
                Text = recovered ?? L("Choose a folder, then preview. Nothing changes until you run the plan.") };
            var progress = new ProgressBar { Name = "batchProgress", Dock = DockStyle.Top, Height = 14, Visible = false };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
            Func<string, string, Button> action = (name, text) => {
                var b = new Button { Name = name, Text = text, AutoSize = true };
                actions.Controls.Add(b);
                return b;
            };
            var plan = action("batchPlan", L("Preview"));
            var run = action("batchRun", L("Run"));
            var pause = action("batchPause", L("Pause"));
            var stop = action("batchStop", L("Cancel run"));
            var undo = action("batchUndo", L("Undo last run"));
            var close = action("cancel", L("Close"));
            close.DialogResult = DialogResult.Cancel;
            box.CancelButton = close;
            run.Enabled = pause.Enabled = stop.Enabled = false;

            box.Controls.Add(preview);
            box.Controls.Add(progress);
            box.Controls.Add(summary);
            box.Controls.Add(form);
            box.Controls.Add(actions);

            string planId = null, planMode = null, planKind = null;
            List<Dictionary<string, object>> planItems = null;
            BatchRun images = null;
            bool active = false, closeWhenDone = false;
            var poll = new Timer { Interval = 200 };

            Action refresh = delegate {
                string kind = BatchKey(operation);
                bool converting = kind == "images" || kind == "documents" || kind == "pdfs" || kind == "texts" || kind == "scans";
                foreach (var control in pdfRows) control.Visible = kind == "pdfs";
                foreach (var control in textRows) control.Visible = kind == "texts";
                foreach (var control in ocrRows) control.Visible = kind == "scans";
                foreach (var control in renameRows) control.Visible = kind == "rename" || converting;
                foreach (var control in imageRows) control.Visible = kind == "images";
                if (converting && !copy.Checked) copy.Checked = true;
                by.Visible = byCaption.Visible = kind == "organize";
                foreach (Control control in form.Controls) if (!(control is Label)) control.Enabled = !active;
                if (!active) {
                    copy.Enabled = inPlace.Enabled = collision.Enabled = errors.Enabled = kind != "duplicates";
                    inPlace.Enabled = kind != "duplicates" && !converting;
                    quality.Enabled = BatchKey(format) != "png";
                    destination.Enabled = destinationBrowse.Enabled = kind != "duplicates" && copy.Checked;
                }
                plan.Text = kind == "duplicates" ? L("Search") : L("Preview");
                run.Enabled = !active && planId != null && kind != "duplicates";
                pause.Enabled = stop.Enabled = active;
                plan.Enabled = undo.Enabled = !active;
            };
            Action invalidate = delegate {
                if (active) return;
                planId = null;
                rows.Clear(); preview.VirtualListSize = 0;
                refresh();
            };
            foreach (Control control in form.Controls) {
                if (control is TextBox) control.TextChanged += delegate { invalidate(); };
                else if (control is ComboBox) ((ComboBox)control).SelectedIndexChanged += delegate { invalidate(); };
                else if (control is CheckBox) ((CheckBox)control).CheckedChanged += delegate { invalidate(); };
                else if (control is RadioButton) ((RadioButton)control).CheckedChanged += delegate { invalidate(); };
                else if (control is NumericUpDown) ((NumericUpDown)control).ValueChanged += delegate { invalidate(); };
            }
            Action<Exception> fail = ex => { summary.Text = BatchMessage(BatchDetail(ex)); journal.Write("batch error " + BatchDetail(ex)); };

            Func<Dictionary<string, object>> request = delegate {
                var labels = new Dictionary<string, string>();
                foreach (var pair in new[] { "images:Images", "pdf:PDF", "documents:Documents", "spreadsheets:Spreadsheets",
                    "presentations:Presentations", "archives:Archives", "audio:Audio", "video:Video", "other:Other",
                    "small:Small", "medium:Medium", "large:Large" }) {
                    string[] parts = pair.Split(':');
                    labels[parts[0]] = L(parts[1]);
                }
                return new Dictionary<string, object> {
                    { "root", source.Text.Trim() }, { "recursive", recursive.Checked },
                    { "include", Patterns(include.Text) }, { "exclude", Patterns(exclude.Text) },
                    { "sort", BatchKey(sort) }, { "descending", descending.Checked }, { "kind", BatchKey(operation) },
                    { "mode", copy.Checked ? "copy" : "inplace" }, { "destination", destination.Text.Trim() },
                    { "collision", BatchKey(collision) }, { "by", BatchKey(by) }, { "labels", labels }, { "output", BatchKey(format) },
                    { "pdf", new Dictionary<string, object> { { "metadata", pdfMetadata.Checked }, { "attachments", pdfAttachments.Checked },
                        { "javascript", pdfScripts.Checked }, { "compress", pdfCompress.Checked } } },
                    { "text", new Dictionary<string, object> { { "page_marks", pageMarks.Checked } } },
                    { "ocr", new Dictionary<string, object> { { "languages", BatchKey(ocrLanguages) }, { "force", ocrForce.Checked } } },
                    { "rules", new Dictionary<string, object> {
                        { "template", template.Text }, { "prefix", prefix.Text }, { "suffix", suffix.Text },
                        { "find", find.Text }, { "replace", replace.Text }, { "case", BatchKey(letterCase) },
                        { "numbering", new Dictionary<string, object> { { "start", (int)start.Value }, { "step", (int)step.Value },
                            { "pad", (int)pad.Value }, { "digits", BatchKey(digits) } } } } } };
            };

            Func<string, object> readReport = path => new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                .DeserializeObject(File.ReadAllText(path));
            Action<Dictionary<string, object>> showResult = status => {
                string state = (string)status["state"];
                string error = status.ContainsKey("error") ? status["error"] as string : null;
                if (status["job"] as string == "duplicates") {
                    rows.Clear();
                    preview.VirtualListSize = 0;
                    if (state != "done") {
                        summary.Text = state == "cancelled" ? L("Search cancelled.") : BatchMessage(error ?? "Failed");
                        return;
                    }
                    var result = (Dictionary<string, object>)readReport((string)status["report"]);
                    int group = 0;
                    foreach (Dictionary<string, object> g in (IEnumerable)result["groups"]) {
                        group++;
                        string size = Convert.ToInt64(g["size"]).ToString("N0") + " " + L("bytes");
                        foreach (string file in (IEnumerable)g["files"])
                            rows.Add(new[] { file, L("Group") + " " + group + " · " + size, L("Identical content") });
                    }
                    preview.VirtualListSize = rows.Count;
                    summary.Text = group == 0 ? L("No duplicate files found.") :
                        String.Format(L("{0} groups of identical files. {1} bytes could be freed. Nothing was deleted."),
                            group, Convert.ToInt64(result["reclaimable"]).ToString("N0"));
                    return;
                }
                if (status["job"] as string != "run") return;
                int done = status.ContainsKey("succeeded") ? Convert.ToInt32(status["succeeded"]) : 0;
                int failed = status.ContainsKey("failed") ? Convert.ToInt32(status["failed"]) : 0;
                summary.Text = state == "done" ? String.Format(L("Finished: {0} files done, {1} failed."), done, failed) :
                    state == "cancelled" ? (planMode == "inplace" ? L("Cancelled. Every file was restored.") :
                        String.Format(L("Cancelled after {0} files. The originals were not changed."), done)) :
                    (planMode == "inplace" ? L("Failed. Every file was restored.") + " " : "") + BatchMessage(error ?? "Failed");
                rows.Clear();
                if (status.ContainsKey("outcomes"))
                    foreach (Dictionary<string, object> o in (IEnumerable)status["outcomes"])
                        rows.Add(new[] { (string)o["source"], o["target"] as string ?? "", (string)o["outcome"] == "done" ? L("Done") :
                            L("Failed") + (o["error"] != null ? " (" + BatchMessage((string)o["error"]) + ")" : "") });
                else if (status.ContainsKey("report"))
                    foreach (Dictionary<string, object> o in (IEnumerable)readReport((string)status["report"]))
                        rows.Add(new[] { (string)o["source"], o["target"] as string ?? "", (string)o["outcome"] == "done" ? L("Done") :
                            L("Failed") + (o["error"] != null ? " (" + BatchMessage((string)o["error"]) + ")" : "") });
                preview.VirtualListSize = rows.Count;
            };

            poll.Tick += async delegate {
                poll.Stop();
                Dictionary<string, object> status;
                try { status = images != null ? images.Status() : await BatchWorker.Call(new { cmd = "status" }); }
                catch (Exception ex) { fail(ex); active = false; progress.Visible = false; refresh(); return; }
                string state = (string)status["state"];
                int total = status.ContainsKey("total") ? Convert.ToInt32(status["total"]) : 0;
                int done = status.ContainsKey("done") ? Convert.ToInt32(status["done"]) : 0;
                progress.Maximum = Math.Max(1, total);
                progress.Value = Math.Min(progress.Maximum, done);
                if (state == "running" || state == "paused") {
                    summary.Text = (state == "paused" ? L("Paused") : L("Working…")) + " " + done + " / " + total;
                    pause.Text = state == "paused" ? L("Resume") : L("Pause");
                    poll.Start();
                    return;
                }
                active = false;
                images = null;
                progress.Visible = false;
                pause.Text = L("Pause");
                try { showResult(status); } catch (Exception ex) { fail(ex); }
                refresh();
                journal.Write("batch " + status["job"] + " " + state);
                if (closeWhenDone) box.Close();
            };

            plan.Click += async delegate {
                var req = request();
                try {
                    if (BatchKey(operation) == "duplicates") {
                        req["cmd"] = "duplicates";
                        await BatchWorker.Call(req);
                        active = true; progress.Visible = true; refresh(); poll.Start();
                        return;
                    }
                    req["cmd"] = "plan";
                    var reply = await BatchWorker.Call(req);
                    var full = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                        .Deserialize<Dictionary<string, object>>(File.ReadAllText((string)reply["plan_file"]));
                    rows.Clear();
                    planItems = ((IEnumerable)full["items"]).Cast<Dictionary<string, object>>().ToList();
                    planKind = (string)full["kind"];
                    foreach (Dictionary<string, object> item in planItems)
                        rows.Add(new[] { (string)item["source"], (string)item["target"],
                            BatchStatus((string)item["status"], item.ContainsKey("problem") ? (string)item["problem"] : null) });
                    preview.VirtualListSize = rows.Count;
                    var counts = (Dictionary<string, object>)reply["summary"];
                    Func<string, int> count = k => counts.ContainsKey(k) ? Convert.ToInt32(counts[k]) : 0;
                    bool blocked = (bool)reply["blocked"];
                    planId = blocked || count("ok") == 0 ? null : (string)reply["id"];
                    planMode = (string)req["mode"];
                    summary.Text = String.Format(L("{0} files: {1} ready, {2} unchanged, {3} skipped."), rows.Count,
                        count("ok"), count("unchanged"), count("conflict") + count("invalid")) +
                        (blocked ? " " + L("A name is already used, so the plan stops before running.") : "") +
                        (reply.ContainsKey("unsupported") && Convert.ToInt32(reply["unsupported"]) > 0 ?
                            " " + String.Format(planKind == "documents" ? L("{0} files are not DOCX, XLSX or PPTX and were left out.") :
                                planKind == "pdfs" || planKind == "texts" ? L("{0} files are not PDFs and were left out.") :
                                planKind == "scans" ? L("{0} files are not PDFs or images and were left out.") :
                                L("{0} files are not JPEG or PNG and were left out."), reply["unsupported"]) : "");
                } catch (Exception ex) { fail(ex); planId = null; }
                refresh();
            };

            run.Click += async delegate {
                if (planId == null) return;
                bool inplace = planMode == "inplace";
                if (inplace && WorkspacePrompt("BatchConfirm", L("Mo Batch"),
                    String.Format(L("Rename or move {0} original files? If anything fails, every file is restored."), rows.Count),
                    "Run") != DialogResult.Yes) return;
                try {
                    if (planKind == "images" || planKind == "documents") {
                        images = new BatchRun(planId, planItems, BatchKey(errors), batchJournal, planKind == "images" ?
                            ImageConverter.For(new ImageBatchOptions {
                                MaxWidth = (int)maxWidth.Value, MaxHeight = (int)maxHeight.Value, Output = BatchKey(format),
                                Quality = (int)quality.Value, Watermark = watermark.Text, Position = BatchKey(position),
                                Opacity = (int)opacity.Value, KeepDate = keepDate.Checked }) : OfficeToPdf);
                        if (planKind == "documents") images.Cancelling += CancelExport;
                        images.Start();
                    } else
                    await BatchWorker.Call(new { cmd = "run", id = planId, journal = batchJournal, confirmed = inplace,
                        on_error = BatchKey(errors) });
                    planId = null;
                    active = true; progress.Value = 0; progress.Visible = true;
                    refresh();
                    poll.Start();
                } catch (Exception ex) { fail(ex); }
            };
            pause.Click += async delegate {
                if (images != null) { if (pause.Text == L("Pause")) images.Pause(); else images.Resume(); return; }
                try { await BatchWorker.Call(new { cmd = pause.Text == L("Pause") ? "pause" : "resume" }); }
                catch (Exception ex) { fail(ex); }
            };
            stop.Click += async delegate {
                if (images != null) { images.Cancel(); return; }
                try { await BatchWorker.Call(new { cmd = "cancel" }); } catch (Exception ex) { fail(ex); }
            };
            undo.Click += async delegate {
                try {
                    var history = await BatchWorker.Call(new { cmd = "history", journal = batchJournal });
                    var runs = ((IEnumerable)history["runs"]).Cast<Dictionary<string, object>>().ToList();
                    if (runs.Count == 0) { summary.Text = BatchMessage("NothingToUndo"); return; }
                    if (WorkspacePrompt("BatchUndo", L("Mo Batch"),
                        String.Format(L("Restore the original names of {0} files from the last run?"), runs[0]["count"]),
                        "Undo last run") != DialogResult.Yes) return;
                    var reply = await BatchWorker.Call(new { cmd = "undo", journal = batchJournal, id = runs[0]["id"] });
                    summary.Text = String.Format(L("{0} files restored."), reply["restored"]);
                    invalidate();
                } catch (Exception ex) { fail(ex); }
            };
            box.FormClosing += async (s, e) => {
                if (!active) return;
                e.Cancel = true;
                if (closeWhenDone) return;
                if (WorkspacePrompt("BatchCloseRunning", L("Mo Batch"),
                    L("A batch is running. Cancel it and close? An in-place run restores every file."), "Cancel run") != DialogResult.Yes) return;
                closeWhenDone = true;
                if (images != null) { images.Cancel(); return; }
                try { await BatchWorker.Call(new { cmd = "cancel" }); } catch (Exception ex) { fail(ex); }
            };
            operation.SelectedIndexChanged += delegate { refresh(); };
            copy.CheckedChanged += delegate { refresh(); };
            format.SelectedIndexChanged += delegate { refresh(); };
            refresh();
            Colorize(box);
            box.ShowDialog(this);
            poll.Dispose();
            tip.Dispose();
        }
    }
}
