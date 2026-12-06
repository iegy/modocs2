using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// R13 Mo Automation: recipes of chained Mo Batch steps. recipe.py validates
// recipes and maps requests to steps with fixed Arabic and English phrases;
// nothing here guesses or runs anything that is not one of the listed steps.
// Every step writes copies into a private staging folder; only the last step
// writes to the chosen destination, create-only, and originals are only read.
internal sealed class AutomationParam
{
    internal string Op, Key, Kind, Label;
    internal string[] Keys, Labels;
    internal int Min, Max;
}

internal sealed class AutomationRun
{
    internal volatile bool Cancelled;
    internal BatchRun Current;
    internal int Step, Steps, Done, Total;
    internal readonly List<string[]> Rows = new List<string[]>();
}

internal sealed partial class Shell
{
    static readonly string recipeStore = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MoDocs", "Recipes");
    static readonly string[] automationOps = { "rename", "organize", "images", "office_pdf", "pdf_clean", "pdf_text", "ocr",
        "archive_pack", "archive_convert" };
    bool stagesCleaned;
    int automationRuns;  // recipe runs in progress (window or unattended)

    internal static string RecipeStore { get { return recipeStore; } }

    static AutomationParam Param(string op, string key, string kind, string label, int min = 0, int max = 0,
        string[] keys = null, string[] labels = null) {
        return new AutomationParam { Op = op, Key = key, Kind = kind, Label = label, Min = min, Max = max, Keys = keys, Labels = labels };
    }

    static readonly AutomationParam[] automationParams = {
        Param("rename", "template", "text", "Name pattern"),
        Param("rename", "prefix", "text", "Add before"),
        Param("rename", "suffix", "text", "Add after"),
        Param("rename", "find", "text", "Find"),
        Param("rename", "replace", "text", "Replace with"),
        Param("rename", "case", "choice", "Letter case", 0, 0, new[] { "keep", "lower", "upper" }, new[] { "Keep letter case", "lowercase", "UPPERCASE" }),
        Param("rename", "start", "number", "Start at", 0, 999999),
        Param("rename", "step", "number", "Step", 1, 1000),
        Param("rename", "pad", "number", "Digits", 0, 8),
        Param("rename", "digits", "choice", "Numerals", 0, 0, new[] { "western", "arabic", "latin", "arabic-letters" },
            new[] { "1 2 3", "١ ٢ ٣", "a b c", "ا ب ت" }),
        Param("organize", "by", "choice", "Organize", 0, 0, new[] { "type", "date", "size" }, new[] { "By type", "By year and month", "By size" }),
        Param("images", "max_width", "number", "Maximum width", 0, 20000),
        Param("images", "max_height", "number", "Maximum height", 0, 20000),
        Param("images", "format", "choice", "Format", 0, 0, new[] { "keep", "jpeg", "png" }, new[] { "Keep the format", "JPEG", "PNG" }),
        Param("images", "quality", "number", "JPEG quality", 1, 100),
        Param("images", "watermark", "text", "Watermark text"),
        Param("images", "position", "choice", "Watermark position", 0, 0, new[] { "end", "start", "center" },
            new[] { "Corner at the end of the text", "Corner at the start of the text", "Center" }),
        Param("images", "opacity", "number", "Opacity %", 10, 100),
        Param("pdf_clean", "metadata", "flag", "Remove author and other metadata"),
        Param("pdf_clean", "attachments", "flag", "Remove attached files"),
        Param("pdf_clean", "javascript", "flag", "Remove scripts and automatic actions"),
        Param("pdf_clean", "compress", "flag", "Compress (never larger than the original)"),
        Param("pdf_text", "page_marks", "flag", "Mark where each page starts"),
        Param("ocr", "languages", "choice", "Text language", 0, 0, new[] { "ara+eng", "ara", "eng" },
            new[] { "Arabic and English", "Arabic", "English" }),
        Param("ocr", "force", "flag", "Also recognize pages that already have text"),
        Param("archive_pack", "kind", "choice", "Archive format", 0, 0, new[] { "zip", "7z", "tar.gz" }, new[] { "ZIP", "7Z", "TAR.GZ" }),
        Param("archive_pack", "level", "number", "Compression level (0 only stores)", 0, 9),
        Param("archive_convert", "kind", "choice", "Archive format", 0, 0, new[] { "zip", "7z", "tar.gz" }, new[] { "ZIP", "7Z", "TAR.GZ" }),
        Param("archive_convert", "level", "number", "Compression level (0 only stores)", 0, 9),
    };

    static readonly Dictionary<string, object> automationDefaults = new Dictionary<string, object> {
        { "template", "{name}" }, { "prefix", "" }, { "suffix", "" }, { "find", "" }, { "replace", "" }, { "case", "keep" },
        { "start", 1 }, { "step", 1 }, { "pad", 0 }, { "digits", "western" }, { "by", "type" }, { "max_width", 0 },
        { "max_height", 0 }, { "format", "keep" }, { "quality", 85 }, { "watermark", "" }, { "position", "end" },
        { "opacity", 40 }, { "metadata", false }, { "attachments", false }, { "javascript", false }, { "compress", false },
        { "page_marks", false }, { "languages", "ara+eng" }, { "force", false }, { "kind", "zip" }, { "level", 6 },
    };

    string OpLabel(string op) {
        switch (op) {
            case "rename": return L("Rename or number");
            case "organize": return L("Organize into folders");
            case "images": return L("Resize or convert images");
            case "office_pdf": return L("Office files to PDF");
            case "pdf_clean": return L("Clean or compress PDFs");
            case "pdf_text": return L("Extract text from PDFs");
            case "ocr": return L("Make scans searchable (OCR)");
            case "archive_pack": return L("Compress each file into an archive");
            case "archive_convert": return L("Convert archives to another format");
            default: return op;
        }
    }

    string AutomationMessage(string code) {
        switch (code) {
            case "EmptyRequest": return L("Write what the recipe should do.");
            case "NotUnderstood": return L("Part of the request was not understood. Try one of the example phrases.");
            case "ResizeTo": return L("Resize to what size? For example: resize images to 1280.");
            case "WatermarkText": return L("What should the watermark say? Put the text in quotes.");
            case "ConvertWhat": return L("Convert what? Office files can become PDF, PDFs can become text, and images can become JPEG or PNG.");
            case "RenameTo": return L("Rename to what? Put the new name in quotes or ask for numbering.");
            case "DuplicatesSeparately": return L("Finding duplicates is in Mo Batch; it never deletes files.");
            case "ImagesUseQuality": return L("Images are compressed by saving them at a lower JPEG quality.");
            case "NoSteps": return L("Add at least one step.");
            case "TooManySteps": return L("A recipe can have up to 12 steps.");
            case "NameRequired": return L("Name the recipe before saving.");
            case "BadParameter": case "BadRecipe": case "UnknownOperation": return L("The recipe has a value that is not allowed.");
            case "TooManyRecipes": return L("Up to 200 recipes can be saved.");
            case "FoldersRequired": return L("Automatic runs need a source folder and a destination folder.");
            case "FoldersOverlap": return L("For automatic runs, neither folder can be inside the other.");
            case "BadSchedule": return L("Choose a valid time for the schedule.");
            case "ScheduleFailed": return L("Windows did not accept the scheduled task.");
            case "SchedulePathTooLong": return L("MoDocs is installed in a folder path too long for a scheduled task.");
            case "AutomationDeclined": return L("Automatic runs were not turned on.");
            default: return BatchMessage(code);
        }
    }

    static Dictionary<string, object> Dict(object value) {
        return value as Dictionary<string, object> ?? new Dictionary<string, object>();
    }

    static object Copy(object value) {
        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        return serializer.DeserializeObject(serializer.Serialize(value));
    }

    string StepText(Dictionary<string, object> step, int index) {
        var parts = new List<string>();
        var values = Dict(step.ContainsKey("params") ? step["params"] : null);
        foreach (var p in automationParams.Where(p => p.Op == (string)step["op"])) {
            if (!values.ContainsKey(p.Key) || Equals(Convert.ToString(values[p.Key]), Convert.ToString(automationDefaults[p.Key]))) continue;
            object v = values[p.Key];
            string shown = p.Kind == "flag" ? "" : p.Kind == "choice" ? L(p.Labels[Math.Max(0, Array.IndexOf(p.Keys, (string)v))]) :
                Convert.ToString(v);
            parts.Add(L(p.Label) + (shown.Length > 0 ? " " + shown : ""));
        }
        var when = Dict(step.ContainsKey("when") ? step["when"] : null);
        string rule = "";
        if (when.Count > 0) {
            var bits = new List<string>();
            if (when.ContainsKey("type")) bits.Add(TypeLabel((string)when["type"]));
            if (when.ContainsKey("name_contains")) bits.Add(String.Format(L("name contains “{0}”"), when["name_contains"]));
            if (when.ContainsKey("larger_than_kb")) bits.Add(String.Format(L("larger than {0} KB"), when["larger_than_kb"]));
            bool negate = when.ContainsKey("negate") && (bool)when["negate"];
            rule = " · " + (negate ? L("except") : L("only")) + " " + String.Join(L(", "), bits);
        }
        return (index + 1) + ". " + OpLabel((string)step["op"]) + (parts.Count > 0 ? ": " + String.Join(L(", "), parts) : "") + rule;
    }

    string TypeLabel(string type) {
        switch (type) {
            case "image": return L("images");
            case "office": return L("Office files");
            case "pdf": return L("PDFs");
            case "archive": return L("archives");
            default: return L("other files");
        }
    }

    // Run every step of a validated recipe. Each step is planned by the
    // worker; plain copies and PDF cleaning run in the worker, images and
    // Office files in the shell. Files that fail stay out of later steps.
    internal async Task<Dictionary<string, object>> RunRecipe(Dictionary<string, object> recipe, string source, string destination,
        AutomationRun run, IList<string> only = null) {
        string runId = Guid.NewGuid().ToString("N").Substring(0, 12);
        string stages = Path.Combine(batchJournal, "stage-" + runId);
        var steps = ((IEnumerable)recipe["steps"]).Cast<Dictionary<string, object>>().ToList();
        string onError = (string)recipe["on_error"];
        string state = "done", error = null;
        int failed = 0, finalDone = 0, skipped = 0;
        run.Steps = steps.Count;
        var labels = new Dictionary<string, string>();
        foreach (var pair in new[] { "images:Images", "pdf:PDF", "documents:Documents", "spreadsheets:Spreadsheets",
            "presentations:Presentations", "archives:Archives", "audio:Audio", "video:Video", "other:Other",
            "small:Small", "medium:Medium", "large:Large" }) {
            string[] parts = pair.Split(':');
            labels[parts[0]] = L(parts[1]);
        }
        var reader = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        automationRuns++;
        try {
            for (int i = 0; i < steps.Count; i++) {
                if (run.Cancelled) { state = "cancelled"; break; }
                bool last = i == steps.Count - 1;
                string from = i == 0 ? source : Path.Combine(stages, i.ToString());
                string to = last ? destination : Path.Combine(stages, (i + 1).ToString());
                if (!last) Directory.CreateDirectory(to);
                if (i > 0 && !Directory.Exists(from)) break;
                run.Step = i + 1; run.Done = 0; run.Total = 0;
                var req = new Dictionary<string, object> {
                    { "cmd", "plan" }, { "kind", "step" }, { "root", from }, { "destination", to }, { "step", steps[i] },
                    { "recursive", i == 0 ? recipe["recursive"] : true }, { "sort", "name" }, { "labels", labels },
                    { "include", i == 0 ? recipe["include"] : new object[0] }, { "exclude", i == 0 ? recipe["exclude"] : new object[0] },
                    { "collision", last ? recipe["collision"] : "suffix" } };
                if (i == 0 && only != null) req["only"] = only;
                var reply = await BatchWorker.Call(req);
                if ((bool)reply["blocked"]) { state = "failed"; error = "PlanBlocked"; break; }
                var plan = reader.Deserialize<Dictionary<string, object>>(File.ReadAllText((string)reply["plan_file"]));
                var items = ((IEnumerable)plan["items"]).Cast<Dictionary<string, object>>().ToList();
                skipped += items.Count(item => (string)item["status"] != "ok");
                var outcomes = new List<Dictionary<string, object>>();
                int native = Convert.ToInt32(reply["count"]) - Convert.ToInt32(reply["external"]) -
                    items.Count(item => (string)item["status"] != "ok");
                run.Total = items.Count(item => (string)item["status"] == "ok");
                string stepError = null;
                if (native > 0) {
                    await BatchWorker.Call(new { cmd = "run", id = reply["id"], journal = batchJournal, on_error = onError });
                    Dictionary<string, object> status;
                    while (true) {
                        status = await BatchWorker.Call(new { cmd = "status" });
                        string s = (string)status["state"];
                        run.Done = Convert.ToInt32(status["done"]);
                        if (s != "running" && s != "paused") break;
                        if (run.Cancelled) await BatchWorker.Call(new { cmd = "cancel" });
                        await Task.Delay(150);
                    }
                    if (status.ContainsKey("report"))
                        outcomes.AddRange(((IEnumerable)reader.DeserializeObject(File.ReadAllText((string)status["report"])))
                            .Cast<Dictionary<string, object>>());
                    if ((string)status["state"] == "cancelled") { state = "cancelled"; }
                    else if ((string)status["state"] == "failed") stepError = status["error"] as string ?? "Failed";
                }
                var external = items.Where(item => (string)item["status"] == "ok" && item.ContainsKey("action") &&
                    ((string)item["action"] == "image" || (string)item["action"] == "office")).ToList();
                if (external.Count > 0 && state != "cancelled" && stepError == null) {
                    var first = external.FirstOrDefault(item => (string)item["action"] == "image");
                    Func<BatchRun, Dictionary<string, object>, int, Task<string>> images = null;
                    if (first != null) {
                        var o = Dict(first["options"]);
                        images = ImageConverter.For(new ImageBatchOptions {
                            MaxWidth = Convert.ToInt32(o["max_width"]), MaxHeight = Convert.ToInt32(o["max_height"]),
                            Output = (string)o["format"], Quality = Convert.ToInt32(o["quality"]), Watermark = (string)o["watermark"],
                            Position = (string)o["position"], Opacity = Convert.ToInt32(o["opacity"]), KeepDate = true });
                    }
                    int offset = run.Done;
                    var shellRun = new BatchRun(runId + "-" + (i + 1), external, onError, batchJournal,
                        (r, item, index) => (string)item["action"] == "image" ? images(r, item, index) : OfficeToPdf(r, item, index));
                    if (external.Any(item => (string)item["action"] == "office")) shellRun.Cancelling += CancelExport;
                    run.Current = shellRun;
                    if (run.Cancelled) shellRun.Cancel();
                    shellRun.Start();
                    while (!shellRun.Task.IsCompleted) {
                        run.Done = offset + Convert.ToInt32(shellRun.Status()["done"]);
                        await Task.WhenAny(shellRun.Task, Task.Delay(150));
                    }
                    run.Current = null;
                    var status = shellRun.Status();
                    outcomes.AddRange(((IEnumerable)status["outcomes"]).Cast<Dictionary<string, object>>());
                    if ((string)status["state"] == "cancelled") state = "cancelled";
                    else if ((string)status["state"] == "failed") stepError = status["error"] as string ?? "Failed";
                }
                foreach (var o in outcomes.Where(o => (string)o["outcome"] != "done")) {
                    failed++;
                    run.Rows.Add(new[] { (string)o["source"], String.Format(L("Step {0}"), i + 1),
                        L("Failed") + (o["error"] != null ? " (" + AutomationMessage((string)o["error"]) + ")" : "") });
                }
                if (last) {
                    foreach (var o in outcomes.Where(o => (string)o["outcome"] == "done")) {
                        finalDone++;
                        run.Rows.Add(new[] { (string)o["target"], L("Result"), L("Done") });
                    }
                }
                if (state == "cancelled") break;
                if (stepError != null) { state = "failed"; error = stepError; break; }
                if (i > 0) TryDelete(from);
            }
        } catch (Exception ex) {
            state = "failed";
            error = BatchDetail(ex);
        } finally {
            run.Current = null;
            automationRuns--;
            TryDelete(stages);
        }
        return new Dictionary<string, object> { { "state", state }, { "error", error }, { "done", finalDone }, { "failed", failed },
            { "skipped", skipped } };
    }

    static void TryDelete(string folder) {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal async Task OpenAutomation() {
        if (closing) return;
        string recovered = null;
        try {
            recovered = await RecoverBatch();
            if (!stagesCleaned) {
                stagesCleaned = true;
                await BatchWorker.Call(new { cmd = "clean_stages", folder = batchJournal });
            }
        } catch (Exception ex) { Error(ex); }
        using (var box = Dialog(L("Mo Automation"))) {
            box.Name = "MoAutomation";
            box.FormBorderStyle = FormBorderStyle.Sizable;
            box.MinimumSize = new Size(820, 700);
            box.Size = new Size(960, 780);
            var tip = new ToolTip();
            var steps = new List<Dictionary<string, object>>();
            string loadedId = null;
            bool active = false, closeWhenDone = false, editing = false;
            AutomationRun current = null;

            // Assistant
            var askPanel = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(10, 8, 10, 0) };
            askPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            askPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var ask = new TextBox { Name = "autoAsk", Dock = DockStyle.Fill, Multiline = true, Height = 46,
                AccessibleName = L("Describe the recipe") };
            tip.SetToolTip(ask, L("For example: convert Word to PDF, then remove metadata. Or: resize images to 1280 then watermark \"Draft\" then number from 001."));
            var build = new Button { Name = "autoBuild", Text = L("Build steps"), AutoSize = true };
            var answer = new Label { Name = "autoAnswer", AutoSize = true, MaximumSize = new Size(880, 0), Margin = new Padding(3, 4, 3, 6),
                Text = L("Describe what to do in Arabic or English, or add steps yourself. The assistant follows fixed rules and never runs anything by itself.") };
            askPanel.Controls.Add(ask, 0, 0);
            askPanel.Controls.Add(build, 1, 0);
            askPanel.Controls.Add(answer, 0, 1);
            askPanel.SetColumnSpan(answer, 2);

            // Saved recipes
            var saved = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 0, 8, 0), WrapContents = true };
            var recipes = new ComboBox { Name = "autoRecipes", DropDownStyle = ComboBoxStyle.DropDownList, Width = 260,
                AccessibleName = L("Saved recipes") };
            var load = new Button { Name = "autoLoad", Text = L("Open"), AutoSize = true };
            var remove = new Button { Name = "autoDeleteRecipe", Text = L("Delete recipe"), AutoSize = true };
            var name = new TextBox { Name = "autoName", Width = 220, AccessibleName = L("Recipe name") };
            var favorite = new CheckBox { Name = "autoFavorite", Text = L("Favorite"), AutoSize = true, Margin = new Padding(3, 7, 3, 3) };
            var save = new Button { Name = "autoSave", Text = L("Save recipe"), AutoSize = true };
            var export = new Button { Name = "autoExport", Text = L("Export…"), AutoSize = true };
            var import = new Button { Name = "autoImport", Text = L("Import…"), AutoSize = true };
            tip.SetToolTip(export, L("Saves the steps and options to a file you can share. Folders and automatic runs are not included."));
            Func<string, Label> caption = text => new Label { Text = text, AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
            saved.Controls.AddRange(new Control[] { caption(L("Saved recipes")), recipes, load, remove, caption(L("Recipe name")), name, favorite, save, export, import });

            // Steps and their editor
            var middle = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(10, 4, 10, 4) };
            middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            middle.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            middle.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
            left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var list = new ListBox { Name = "autoSteps", Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = L("Steps"),
                HorizontalScrollbar = true };
            tip.SetToolTip(list, L("Alt+Up and Alt+Down move a step. Delete removes it."));
            var stepActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            var addOp = BatchChoice("autoAddOp", automationOps, automationOps.Select(OpLabel).ToArray(), L("Step to add"));
            var add = new Button { Name = "autoAdd", Text = L("Add step"), AutoSize = true };
            var up = new Button { Name = "autoUp", Text = L("Move up"), AutoSize = true };
            var down = new Button { Name = "autoDown", Text = L("Move down"), AutoSize = true };
            var drop = new Button { Name = "autoRemove", Text = L("Remove step"), AutoSize = true };
            stepActions.Controls.AddRange(new Control[] { addOp, add, up, down, drop });
            left.Controls.Add(list, 0, 0);
            left.Controls.Add(stepActions, 0, 1);
            var editor = new TableLayoutPanel { Name = "autoEditor", Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
            editor.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            editor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            middle.Controls.Add(left, 0, 0);
            middle.Controls.Add(editor, 1, 0);

            // Folders and policies
            var form = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 4, Padding = new Padding(10, 0, 10, 0) };
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            Action<Control, Control, Control, Control> row = (a, b, c, d) => {
                int r = form.RowCount++;
                if (a != null) form.Controls.Add(a, 0, r);
                if (b != null) form.Controls.Add(b, 1, r);
                if (c != null) form.Controls.Add(c, 2, r);
                if (d != null) form.Controls.Add(d, 3, r);
            };
            Func<string, string, TextBox> field = (n, accessible) => new TextBox { Name = n, Dock = DockStyle.Fill, AccessibleName = accessible };
            Func<TextBox, string, Button> browse = (target, title) => {
                var button = new Button { Text = L("Browse…"), AutoSize = true, AccessibleName = title };
                button.Click += delegate {
                    using (var pick = new FolderBrowserDialog { Description = title, SelectedPath = target.Text })
                        if (pick.ShowDialog(box) == DialogResult.OK) target.Text = pick.SelectedPath;
                };
                return button;
            };
            var source = field("autoSource", L("Folder"));
            var destination = field("autoDestination", L("Destination folder"));
            row(caption(L("Folder")), source, browse(source, L("Choose the folder to process")), null);
            row(caption(L("Destination folder")), destination, browse(destination, L("Choose where the results go")), null);
            var include = field("autoInclude", L("Only files matching"));
            var exclude = field("autoExclude", L("Skip files matching"));
            row(caption(L("Only files matching")), include, caption(L("Skip files matching")), exclude);
            var recursive = new CheckBox { Name = "autoRecursive", Text = L("Include subfolders"), AutoSize = true };
            var collision = BatchChoice("autoCollision", new[] { "suffix", "skip", "stop" },
                new[] { L("Add a number"), L("Skip the file"), L("Stop before running") }, L("If the name is taken"));
            var errors = BatchChoice("autoErrors", new[] { "stop", "skip", "retry" },
                new[] { L("Stop"), L("Skip the file"), L("Retry, then skip") }, L("If a file fails"));
            row(caption(L("If the name is taken")), collision, caption(L("If a file fails")), errors);
            row(null, recursive, null, null);
            var watch = new CheckBox { Name = "autoWatch", Text = L("Watch the folder while MoDocs is open"), AutoSize = true };
            var every = BatchChoice("autoSchedule", new[] { "", "day", "week" }, new[] { L("Not scheduled"), L("Every day"), L("Every week") },
                L("Schedule"));
            var day = BatchChoice("autoDay", new[] { "MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN" },
                new[] { L("Monday"), L("Tuesday"), L("Wednesday"), L("Thursday"), L("Friday"), L("Saturday"), L("Sunday") }, L("Day"));
            var at = new DateTimePicker { Name = "autoTime", Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true,
                Width = 90, AccessibleName = L("Time"), Value = DateTime.Today.AddHours(21) };
            var timing = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            timing.Controls.AddRange(new Control[] { every, day, at });
            tip.SetToolTip(watch, L("Automatic runs take only files the recipe has not processed before."));
            row(caption(L("Run automatically")), watch, caption(L("Schedule")), timing);
            Action scheduleChanged = delegate { day.Enabled = BatchKey(every) == "week"; at.Enabled = BatchKey(every) != ""; };
            every.SelectedIndexChanged += delegate { scheduleChanged(); };
            scheduleChanged();

            var rows = new List<string[]>();
            var results = new ListView { Name = "autoResults", Dock = DockStyle.Bottom, Height = 150, View = View.Details, VirtualMode = true,
                FullRowSelect = true, AccessibleName = L("Results") };
            results.Columns.Add(L("File"), 420);
            results.Columns.Add(L("Step"), 160);
            results.Columns.Add(L("Status"), 220);
            results.RetrieveVirtualItem += (s, e) => { e.Item = new ListViewItem(rows[e.ItemIndex]); };
            var summary = new Label { Name = "autoSummary", Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(10, 4, 10, 4),
                Text = recovered ?? L("Originals are only read. Results go to the destination folder when every step has finished.") };
            var progress = new ProgressBar { Name = "autoProgress", Dock = DockStyle.Bottom, Height = 14, Visible = false };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
            Func<string, string, Button> action = (n, text) => {
                var b = new Button { Name = n, Text = text, AutoSize = true };
                actions.Controls.Add(b);
                return b;
            };
            var check = action("autoCheck", L("Check"));
            var start = action("autoRun", L("Run recipe"));
            var stop = action("autoStop", L("Cancel run"));
            var history = action("autoHistory", L("History"));
            var close = action("cancel", L("Close"));
            close.DialogResult = DialogResult.Cancel;
            box.CancelButton = close;

            box.Controls.Add(middle);
            box.Controls.Add(saved);
            box.Controls.Add(askPanel);
            box.Controls.Add(form);
            box.Controls.Add(results);
            box.Controls.Add(progress);
            box.Controls.Add(summary);
            box.Controls.Add(actions);

            Action refresh = null;
            Action<Exception> fail = ex => { summary.Text = AutomationMessage(BatchDetail(ex)); journal.Write("automation error " + BatchDetail(ex)); };
            Func<Dictionary<string, object>> recipe = () => new Dictionary<string, object> {
                { "name", name.Text.Trim() }, { "steps", steps }, { "recursive", recursive.Checked }, { "include", Patterns(include.Text) },
                { "exclude", Patterns(exclude.Text) }, { "on_error", BatchKey(errors) }, { "collision", BatchKey(collision) },
                { "favorite", favorite.Checked }, { "source", source.Text.Trim() }, { "destination", destination.Text.Trim() },
                { "watch", watch.Checked }, { "schedule", BatchKey(every) == "" ? null : new Dictionary<string, object> {
                    { "every", BatchKey(every) }, { "time", at.Value.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) },
                    { "day", BatchKey(day) } } } };

            Action showSteps = null;
            Action buildEditor = delegate {
                editing = true;
                editor.SuspendLayout();
                editor.Controls.Clear();
                editor.RowCount = 0;
                int index = list.SelectedIndex;
                if (index < 0 || index >= steps.Count) {
                    editor.Controls.Add(new Label { Text = L("Select a step to change its options."), AutoSize = true, Margin = new Padding(3, 8, 3, 3) }, 0, 0);
                    editor.SetColumnSpan(editor.Controls[0], 2);
                    editor.ResumeLayout(true);
                    editing = false;
                    return;
                }
                var step = steps[index];
                string op = (string)step["op"];
                if (!step.ContainsKey("params") || !(step["params"] is Dictionary<string, object>)) step["params"] = new Dictionary<string, object>();
                var values = (Dictionary<string, object>)step["params"];
                Action<Control, Control> put = (a, b) => {
                    int r = editor.RowCount++;
                    if (a != null) editor.Controls.Add(a, 0, r);
                    if (b != null) editor.Controls.Add(b, 1, r);
                    if (a != null && b == null) editor.SetColumnSpan(a, 2);
                };
                put(new Label { Text = OpLabel(op), AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 6, 3, 6) }, null);
                Action changed = delegate {
                    if (editing) return;
                    list.Items[list.SelectedIndex] = StepText(steps[list.SelectedIndex], list.SelectedIndex);
                };
                foreach (var p in automationParams.Where(p => p.Op == op)) {
                    var param = p;
                    object value = values.ContainsKey(p.Key) ? values[p.Key] : automationDefaults[p.Key];
                    Control input;
                    if (p.Kind == "flag") {
                        var c = new CheckBox { Name = "autoParam_" + p.Key, Text = L(p.Label), AutoSize = true, Checked = Convert.ToBoolean(value) };
                        c.CheckedChanged += delegate { values[param.Key] = c.Checked; changed(); };
                        put(null, c);
                        continue;
                    }
                    if (p.Kind == "number") {
                        var n = new NumericUpDown { Name = "autoParam_" + p.Key, Minimum = p.Min, Maximum = p.Max, Width = 110,
                            AccessibleName = L(p.Label) };
                        n.Value = Math.Max(p.Min, Math.Min(p.Max, Convert.ToInt32(value)));
                        n.ValueChanged += delegate { values[param.Key] = (int)n.Value; changed(); };
                        input = n;
                    } else if (p.Kind == "choice") {
                        var c = BatchChoice("autoParam_" + p.Key, p.Keys, p.Labels.Select(L).ToArray(), L(p.Label));
                        c.SelectedIndex = Math.Max(0, Array.IndexOf(p.Keys, Convert.ToString(value)));
                        c.SelectedIndexChanged += delegate { values[param.Key] = BatchKey(c); changed(); };
                        input = c;
                    } else {
                        var t = new TextBox { Name = "autoParam_" + p.Key, Width = 220, Text = Convert.ToString(value), AccessibleName = L(p.Label),
                            MaxLength = 200 };
                        t.TextChanged += delegate { values[param.Key] = t.Text; changed(); };
                        input = t;
                    }
                    put(new Label { Text = L(p.Label), AutoSize = true, Margin = new Padding(3, 7, 3, 3) }, input);
                }
                if (op == "office_pdf")
                    put(new Label { Text = L("DOCX, XLSX and PPTX files become PDF. Other files pass to the next step unchanged."),
                        AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 4, 3, 8) }, null);
                if (op == "archive_pack")
                    put(new Label { Text = L("Each file that is not an archive is stored in its own archive named after it. Archives pass to the next step unchanged."),
                        AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 4, 3, 8) }, null);
                if (op == "archive_convert")
                    put(new Label { Text = L("ZIP, 7Z, TAR, GZ and RAR archives are rewritten in the chosen format with every entry. Password-protected, damaged or unsafe archives are left unchanged and reported. Other files pass to the next step unchanged."),
                        AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 4, 3, 8) }, null);
                // Optional rule: which files this step changes.
                var when = Dict(step.ContainsKey("when") ? step["when"] : null);
                put(new Label { Text = L("Apply to"), AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 12, 3, 4) }, null);
                var type = BatchChoice("autoWhenType", new[] { "", "image", "office", "pdf", "archive", "other" },
                    new[] { L("All files"), L("images"), L("Office files"), L("PDFs"), L("archives"), L("other files") }, L("File type"));
                type.SelectedIndex = Math.Max(0, Array.IndexOf((string[])type.Tag, when.ContainsKey("type") ? (string)when["type"] : ""));
                var contains = new TextBox { Name = "autoWhenName", Width = 220, AccessibleName = L("Name contains"), MaxLength = 200,
                    Text = when.ContainsKey("name_contains") ? (string)when["name_contains"] : "" };
                var larger = new NumericUpDown { Name = "autoWhenSize", Minimum = 0, Maximum = 10000000, Width = 110,
                    AccessibleName = L("Larger than (KB)"), Value = when.ContainsKey("larger_than_kb") ? Convert.ToInt32(when["larger_than_kb"]) : 0 };
                var negate = new CheckBox { Name = "autoWhenNegate", Text = L("Apply to every other file instead"), AutoSize = true,
                    Checked = when.ContainsKey("negate") && (bool)when["negate"] };
                Action ruleChanged = delegate {
                    if (editing) return;
                    var rule = new Dictionary<string, object>();
                    if (BatchKey(type) != "") rule["type"] = BatchKey(type);
                    if (contains.Text.Trim().Length > 0) rule["name_contains"] = contains.Text.Trim();
                    if (larger.Value > 0) rule["larger_than_kb"] = (int)larger.Value;
                    if (rule.Count > 0 && negate.Checked) rule["negate"] = true;
                    if (rule.Count > 0) step["when"] = rule; else step.Remove("when");
                    negate.Enabled = rule.Count > 0;
                    changed();
                };
                type.SelectedIndexChanged += delegate { ruleChanged(); };
                contains.TextChanged += delegate { ruleChanged(); };
                larger.ValueChanged += delegate { ruleChanged(); };
                negate.CheckedChanged += delegate { ruleChanged(); };
                negate.Enabled = when.Count > 0;
                put(new Label { Text = L("File type"), AutoSize = true, Margin = new Padding(3, 7, 3, 3) }, type);
                put(new Label { Text = L("Name contains"), AutoSize = true, Margin = new Padding(3, 7, 3, 3) }, contains);
                put(new Label { Text = L("Larger than (KB)"), AutoSize = true, Margin = new Padding(3, 7, 3, 3) }, larger);
                put(null, negate);
                put(new Label { Text = L("Files the step does not change pass to the next step as they are."), AutoSize = true,
                    MaximumSize = new Size(380, 0), Margin = new Padding(3, 6, 3, 3) }, null);
                Colorize(editor);
                editor.ResumeLayout(true);
                editing = false;
            };
            showSteps = delegate {
                int keep = list.SelectedIndex;
                list.BeginUpdate();
                list.Items.Clear();
                for (int i = 0; i < steps.Count; i++) list.Items.Add(StepText(steps[i], i));
                list.EndUpdate();
                list.SelectedIndex = steps.Count == 0 ? -1 : Math.Max(0, Math.Min(keep, steps.Count - 1));
                buildEditor();
                refresh();
            };
            Action<int> move = delta => {
                int i = list.SelectedIndex, j = i + delta;
                if (active || i < 0 || j < 0 || j >= steps.Count) return;
                var item = steps[i]; steps[i] = steps[j]; steps[j] = item;
                list.SelectedIndex = -1;
                showSteps();
                list.SelectedIndex = j;
            };
            refresh = delegate {
                foreach (Control c in new Control[] { ask, build, recipes, load, remove, name, favorite, save, export, import, list, addOp, add, up, down, drop,
                    editor, form }) c.Enabled = !active;
                bool any = steps.Count > 0;
                check.Enabled = start.Enabled = !active && any;
                save.Enabled = export.Enabled = !active && any;
                up.Enabled = !active && list.SelectedIndex > 0;
                down.Enabled = !active && list.SelectedIndex >= 0 && list.SelectedIndex < steps.Count - 1;
                drop.Enabled = !active && list.SelectedIndex >= 0;
                load.Enabled = remove.Enabled = !active && recipes.SelectedIndex >= 0;
                stop.Enabled = active;
                history.Enabled = !active;
            };
            Func<Task> loadRecipes = async delegate {
                var reply = await BatchWorker.Call(new { cmd = "recipes", store = recipeStore });
                var all = ((IEnumerable)reply["recipes"]).Cast<Dictionary<string, object>>().Where(r => !r.ContainsKey("broken")).ToList();
                recipes.Tag = all;
                recipes.Items.Clear();
                foreach (var r in all) recipes.Items.Add(((bool)r["favorite"] ? "★ " : "") + (string)r["name"]);
                if (recipes.Items.Count > 0) recipes.SelectedIndex = 0;
                refresh();
            };

            list.SelectedIndexChanged += delegate { if (!editing) buildEditor(); refresh(); };
            list.KeyDown += (s, e) => {
                if (e.Alt && e.KeyCode == Keys.Up) { move(-1); e.Handled = true; }
                else if (e.Alt && e.KeyCode == Keys.Down) { move(1); e.Handled = true; }
                else if (e.KeyCode == Keys.Delete && list.SelectedIndex >= 0 && !active) {
                    steps.RemoveAt(list.SelectedIndex); showSteps(); e.Handled = true;
                }
            };
            up.Click += delegate { move(-1); list.Focus(); };
            down.Click += delegate { move(1); list.Focus(); };
            drop.Click += delegate { if (list.SelectedIndex >= 0) { steps.RemoveAt(list.SelectedIndex); showSteps(); } };
            add.Click += delegate {
                if (steps.Count >= 12) { summary.Text = AutomationMessage("TooManySteps"); return; }
                var step = new Dictionary<string, object> { { "op", BatchKey(addOp) }, { "params", new Dictionary<string, object>() } };
                if (BatchKey(addOp) == "pdf_clean") ((Dictionary<string, object>)step["params"])["metadata"] = true;
                steps.Add(step);
                list.SelectedIndex = -1;
                showSteps();
                list.SelectedIndex = steps.Count - 1;
            };
            build.Click += async delegate {
                try {
                    var reply = await BatchWorker.Call(new { cmd = "assist", text = ask.Text });
                    var found = ((IEnumerable)reply["steps"]).Cast<Dictionary<string, object>>().ToList();
                    var lines = new List<string>();
                    foreach (string q in (IEnumerable)reply["questions"]) lines.Add(AutomationMessage(q));
                    foreach (string part in (IEnumerable)reply["unsupported"])
                        lines.Add(String.Format(L("Not supported: “{0}”. Mo Automation never deletes, sends, uploads or prints files."), part));
                    foreach (string note in (IEnumerable)reply["notes"]) lines.Add(AutomationMessage(note));
                    if (found.Count > 0 && steps.Count + found.Count > 12) lines.Add(AutomationMessage("TooManySteps"));
                    else if (found.Count > 0 && ((IEnumerable)reply["questions"]).Cast<object>().Any())
                        lines.Insert(0, L("Answer the question first; no steps were added."));
                    else if (found.Count > 0) {
                        steps.AddRange(found);
                        lines.Insert(0, String.Format(L("Added {0} steps. Check them, then run."), found.Count));
                    }
                    answer.Text = String.Join(Environment.NewLine, lines);
                    list.SelectedIndex = -1;
                    showSteps();
                } catch (Exception ex) { fail(ex); }
            };
            save.Click += async delegate {
                try {
                    var previous = recipes.Tag as List<Dictionary<string, object>>;
                    var before = previous == null || loadedId == null ? null : previous.FirstOrDefault(r => (string)r["id"] == loadedId);
                    var reply = await BatchWorker.Call(new { cmd = "save_recipe", store = recipeStore, recipe = recipe(), id = loadedId });
                    loadedId = (string)reply["id"];
                    await loadRecipes();
                    var all = (List<Dictionary<string, object>>)recipes.Tag;
                    recipes.SelectedIndex = all.FindIndex(r => (string)r["id"] == loadedId);
                    string message = String.Format(L("Recipe “{0}” saved."), name.Text.Trim());
                    string problem = await ApplyAutomation(loadedId, all[recipes.SelectedIndex], before);
                    if (problem != null) {
                        // Nothing runs automatically unless it was accepted and set up.
                        watch.Checked = false;
                        every.SelectedIndex = 0;
                        await BatchWorker.Call(new { cmd = "save_recipe", store = recipeStore, recipe = recipe(), id = loadedId });
                        await loadRecipes();
                        recipes.SelectedIndex = ((List<Dictionary<string, object>>)recipes.Tag).FindIndex(r => (string)r["id"] == loadedId);
                        await ApplyAutomation(loadedId, ((List<Dictionary<string, object>>)recipes.Tag)[recipes.SelectedIndex], null);
                        message += " " + AutomationMessage(problem);
                    } else if (watch.Checked || BatchKey(every) != "")
                        message += " " + L("It will run automatically and take only files it has not processed before.");
                    summary.Text = message;
                } catch (Exception ex) { fail(ex); }
            };
            Action<Dictionary<string, object>> show = null;
            load.Click += delegate {
                var all = recipes.Tag as List<Dictionary<string, object>>;
                if (all == null || recipes.SelectedIndex < 0) return;
                var chosen = (Dictionary<string, object>)Copy(all[recipes.SelectedIndex]);
                show(chosen);
                loadedId = (string)chosen["id"];
                summary.Text = String.Format(L("Recipe “{0}” opened."), name.Text);
            };
            import.Click += async delegate {
                using (var pick = new OpenFileDialog { Filter = L("MoDocs recipe") + " (*.modocs-recipe)|*.modocs-recipe", Title = L("Import…") }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    try {
                        var reply = await BatchWorker.Call(new { cmd = "import_recipe", path = pick.FileName });
                        var chosen = (Dictionary<string, object>)reply["recipe"];
                        chosen["favorite"] = false;
                        show(chosen);
                        loadedId = null;
                        summary.Text = String.Format(L("Recipe “{0}” imported. Check it, then save it to keep it."), name.Text);
                    } catch (Exception ex) { fail(ex); }
                }
            };
            export.Click += async delegate {
                using (var pick = new SaveFileDialog { Filter = L("MoDocs recipe") + " (*.modocs-recipe)|*.modocs-recipe", Title = L("Export…"),
                    FileName = (name.Text.Trim().Length > 0 ? name.Text.Trim() : L("Recipe")) + ".modocs-recipe", OverwritePrompt = true }) {
                    if (pick.ShowDialog(box) != DialogResult.OK) return;
                    try {
                        await BatchWorker.Call(new { cmd = "export_recipe", path = pick.FileName, recipe = recipe() });
                        summary.Text = String.Format(L("Recipe exported to {0}."), pick.FileName);
                    } catch (Exception ex) { fail(ex); }
                }
            };
            show = chosen => {
                steps.Clear();
                steps.AddRange(((IEnumerable)chosen["steps"]).Cast<Dictionary<string, object>>());
                name.Text = (string)chosen["name"];
                favorite.Checked = (bool)chosen["favorite"];
                recursive.Checked = (bool)chosen["recursive"];
                include.Text = String.Join("; ", ((IEnumerable)chosen["include"]).Cast<string>());
                exclude.Text = String.Join("; ", ((IEnumerable)chosen["exclude"]).Cast<string>());
                collision.SelectedIndex = Array.IndexOf((string[])collision.Tag, (string)chosen["collision"]);
                errors.SelectedIndex = Array.IndexOf((string[])errors.Tag, (string)chosen["on_error"]);
                source.Text = (string)chosen["source"];
                destination.Text = (string)chosen["destination"];
                watch.Checked = (bool)chosen["watch"];
                var planned = chosen["schedule"] as Dictionary<string, object>;
                every.SelectedIndex = planned == null ? 0 : Array.IndexOf((string[])every.Tag, (string)planned["every"]);
                if (planned != null) {
                    day.SelectedIndex = Math.Max(0, Array.IndexOf((string[])day.Tag, (string)planned["day"]));
                    at.Value = DateTime.Today.Add(TimeSpan.Parse((string)planned["time"], System.Globalization.CultureInfo.InvariantCulture));
                }
                list.SelectedIndex = -1;
                showSteps();
            };
            remove.Click += async delegate {
                var all = recipes.Tag as List<Dictionary<string, object>>;
                if (all == null || recipes.SelectedIndex < 0) return;
                var chosen = all[recipes.SelectedIndex];
                if (WorkspacePrompt("AutomationDelete", L("Mo Automation"),
                    String.Format(L("Delete the recipe “{0}”? Files are not affected."), chosen["name"]), "Delete recipe") != DialogResult.Yes) return;
                try {
                    await RemoveAutomation((string)chosen["id"]);
                    await BatchWorker.Call(new { cmd = "delete_recipe", store = recipeStore, id = chosen["id"] });
                    if ((string)chosen["id"] == loadedId) loadedId = null;
                    await loadRecipes();
                } catch (Exception ex) { fail(ex); }
            };
            check.Click += async delegate {
                try {
                    var reply = await BatchWorker.Call(new Dictionary<string, object> {
                        { "cmd", "preflight" }, { "recipe", recipe() }, { "root", source.Text }, { "recursive", recursive.Checked },
                        { "include", Patterns(include.Text) }, { "exclude", Patterns(exclude.Text) } });
                    rows.Clear();
                    int idle = 0;
                    foreach (Dictionary<string, object> d in (IEnumerable)reply["steps"]) {
                        var works = ((IEnumerable)d["works_on"]).Cast<string>().Select(TypeLabel).ToList();
                        bool none = (bool)d["idle"];
                        if (none) idle++;
                        rows.Add(new[] { StepText(steps[Convert.ToInt32(d["step"])], Convert.ToInt32(d["step"])), String.Format(L("Step {0}"),
                            Convert.ToInt32(d["step"]) + 1), none ? L("No matching files reach this step") : String.Join(L(", "), works) });
                    }
                    results.VirtualListSize = rows.Count;
                    summary.Text = idle == 0 ? L("Every step has files to work on.") :
                        String.Format(L("{0} steps have no matching files. They will pass files through unchanged."), idle);
                } catch (Exception ex) { fail(ex); }
            };
            var poll = new Timer { Interval = 200 };
            poll.Tick += delegate {
                if (current == null) return;
                progress.Maximum = Math.Max(1, current.Total);
                progress.Value = Math.Min(progress.Maximum, current.Done);
                summary.Text = String.Format(L("Step {0} of {1}: {2} / {3}"), current.Step, current.Steps, current.Done, current.Total);
            };
            start.Click += async delegate {
                if (steps.Count == 0) return;
                var r = recipe();
                try { await BatchWorker.Call(new { cmd = "preflight", recipe = r, root = source.Text }); }
                catch (Exception ex) { fail(ex); return; }
                if (destination.Text.Trim().Length == 0) { summary.Text = AutomationMessage("DestinationRequired"); return; }
                if (automationRuns > 0) { summary.Text = AutomationMessage("Busy"); return; }
                current = new AutomationRun();
                active = true;
                rows.Clear(); results.VirtualListSize = 0;
                progress.Value = 0; progress.Visible = true;
                refresh();
                poll.Start();
                Dictionary<string, object> outcome;
                var clean = new JavaScriptSerializer().DeserializeObject(new JavaScriptSerializer().Serialize(r)) as Dictionary<string, object>;
                outcome = await RunRecipe(clean, source.Text.Trim(), destination.Text.Trim(), current);
                poll.Stop();
                rows.AddRange(current.Rows);
                results.VirtualListSize = rows.Count;
                string state = (string)outcome["state"];
                int done = Convert.ToInt32(outcome["done"]), failed = Convert.ToInt32(outcome["failed"]);
                summary.Text = state == "done" ? String.Format(L("Recipe finished: {0} files in the destination, {1} failed."), done, failed) :
                    state == "cancelled" ? String.Format(L("Cancelled. {0} finished files are in the destination; the originals were not changed."), done) :
                    AutomationMessage((string)outcome["error"] ?? "Failed") + " " +
                        String.Format(L("{0} finished files are in the destination; the originals were not changed."), done);
                try {
                    await BatchWorker.Call(new { cmd = "record_run", store = recipeStore, entry = new Dictionary<string, object> {
                        { "name", name.Text.Trim() }, { "source", source.Text.Trim() }, { "destination", destination.Text.Trim() },
                        { "steps", steps.Count }, { "state", state }, { "done", done }, { "failed", failed } } });
                } catch (Exception ex) { journal.Write("automation history " + BatchDetail(ex)); }
                journal.Write("automation run " + state + " " + done + "/" + failed);
                current = null;
                active = false;
                progress.Visible = false;
                refresh();
                if (closeWhenDone) box.Close();
            };
            stop.Click += delegate {
                if (current == null) return;
                current.Cancelled = true;
                var shellRun = current.Current;
                if (shellRun != null) shellRun.Cancel();
            };
            history.Click += async delegate {
                try {
                    var reply = await BatchWorker.Call(new { cmd = "recipe_history", store = recipeStore });
                    rows.Clear();
                    foreach (Dictionary<string, object> h in (IEnumerable)reply["runs"]) {
                        var when = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Convert.ToDouble(h["time"])).ToLocalTime();
                        string label = h.ContainsKey("name") && ((string)h["name"]).Length > 0 ? (string)h["name"] : L("Unsaved recipe");
                        rows.Add(new[] { label + " · " + h["destination"], when.ToString("g"),
                            String.Format(L("{0} done, {1} failed"), h["done"], h["failed"]) +
                            ((string)h["state"] == "done" ? "" : " · " + ((string)h["state"] == "cancelled" ? L("Cancelled") : L("Failed"))) });
                    }
                    results.VirtualListSize = rows.Count;
                    summary.Text = rows.Count == 0 ? L("No recipe has run yet.") : String.Format(L("The last {0} runs."), rows.Count);
                } catch (Exception ex) { fail(ex); }
            };
            box.FormClosing += (s, e) => {
                if (!active) return;
                e.Cancel = true;
                if (closeWhenDone) return;
                if (WorkspacePrompt("AutomationCloseRunning", L("Mo Automation"),
                    L("A recipe is running. Cancel it and close? Finished files stay in the destination."), "Cancel run") != DialogResult.Yes) return;
                closeWhenDone = true;
                stop.PerformClick();
            };
            Colorize(box);
            showSteps();
            box.Shown += async delegate { try { await loadRecipes(); } catch (Exception ex) { fail(ex); } };
            box.ShowDialog(this);
            poll.Dispose();
            tip.Dispose();
        }
    }
}
