using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Printing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Drawing.Imaging;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;

internal static class WorkspaceSmoke
{
    static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    [DllImport("user32.dll")]
    static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    static extern void mouse_event(uint flags,uint x,uint y,uint data,UIntPtr extra);

    // Queue hardware-style keys and let the normal UI loop open/close modal
    // dialogs. SendWait on this STA can wait inside the modal it just opened.
    static void Key(Keys key, bool control = false, bool shift = false)
    {
        // A person holds a modifier for tens of milliseconds. Released in the
        // same instant, the engine sometimes read Down without Shift and a
        // three-row selection collapsed to one cell on CI.
        bool modified = control || shift;
        if (control) keybd_event((byte)Keys.ControlKey, 0, 0, UIntPtr.Zero);
        if (shift) keybd_event((byte)Keys.ShiftKey, 0, 0, UIntPtr.Zero);
        if (modified) System.Threading.Thread.Sleep(20);
        keybd_event((byte)key, 0, 0, UIntPtr.Zero);
        keybd_event((byte)key, 0, 2, UIntPtr.Zero);
        if (modified) System.Threading.Thread.Sleep(20);
        if (shift) keybd_event((byte)Keys.ShiftKey, 0, 2, UIntPtr.Zero);
        if (control) keybd_event((byte)Keys.ControlKey, 0, 2, UIntPtr.Zero);
    }

    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetLastActivePopup(IntPtr owner);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr dialog,int id);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, string lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    delegate bool EnumWindow(IntPtr window, IntPtr context);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindow callback, IntPtr context);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, System.Text.StringBuilder buffer, int capacity);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, System.Text.StringBuilder buffer, int capacity);
    [StructLayout(LayoutKind.Sequential)]
    struct WindowRect { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window,out WindowRect bounds);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window,uint relationship);

    static IntPtr VisibleHelperWindow(Process helper, string className,string caption=null) {
        if (helper == null || helper.HasExited) return IntPtr.Zero;
        IntPtr dialog = IntPtr.Zero;
        uint processId = (uint)helper.Id;
        EnumWindows(delegate(IntPtr window, IntPtr context) {
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            if (pid != processId || !IsWindowVisible(window)) return true;
            var name = new System.Text.StringBuilder(128);
            GetClassName(window,name,name.Capacity);
            if (className != null && name.ToString() != className) return true;
            if (caption != null) {
                var title=new System.Text.StringBuilder(128);
                GetWindowText(window,title,title.Capacity);
                if(title.ToString()!=caption) return true;
            }
            dialog = window;
            return false;
        },IntPtr.Zero);
        return dialog;
    }

    static async Task CloseTemplate(Shell shell, DocumentTab tab, string stage)
    {
        var child = tab.Child;
        uint enginePid;
        GetWindowThreadProcessId(child, out enginePid);
        if (Environment.GetEnvironmentVariable("MODOCS_GUI_DIAGNOSTICS") == null) {
            // Keep this path as immediate as the original regression, without an extra UNO query.
            bool wasBusy = tab.Busy;
            using (var engine = Process.GetProcessById((int)enginePid)) {
                // Retain the process handle through close to observe its real exit status on failure.
                var processHandle = engine.Handle;
                bool closedImmediately = await shell.CloseDocument(tab);
                if (!closedImmediately) {
                    bool exited = engine.WaitForExit(2000);
                    Console.Error.WriteLine("{0}: engine={1} pid={2} exited={3} exitCode={4} nativeChild={5}",
                        stage, "UNO", enginePid, exited, exited ? engine.ExitCode.ToString("X8") : "running",
                        Shell.IsChild(shell.Handle, child));
                }
                Require(closedImmediately && tab.IsDisposed && shell.Current == null && !Shell.IsChild(shell.Handle, child),
                    stage + " tab=" + tab.Id + " busyBefore=" + wasBusy + " error=" + shell.LastError);
            }
            return;
        }
        Console.WriteLine("{0}: tab={1} busy={2} dirty={3} selected={4} embedded={5} enginePID={6} foreground={7}",
            stage, tab.Id, tab.Busy, tab.Dirty, shell.Current == tab,
            Shell.IsChild(tab.Surface.Handle, tab.Child), enginePid, GetForegroundWindow());
        var elapsed=Stopwatch.StartNew();
        using (var timer = new Timer { Interval = 100 }) {
            timer.Tick += delegate {
                var popup = GetLastActivePopup(shell.Handle);
                if (popup != shell.Handle && popup != IntPtr.Zero && IsWindowVisible(popup)) {
                    timer.Stop();
                    var caption=new System.Text.StringBuilder(128);
                    GetWindowText(popup,caption,caption.Capacity);
                    var dialog=Application.OpenForms.Cast<Form>().FirstOrDefault(form=>form.Handle==popup);
                    Console.WriteLine("{0}: popup={1} foreground={2} form={3} title={4} elapsed-ms={5}",
                        stage,popup,GetForegroundWindow(),dialog==null ? "native" : dialog.Name,caption,elapsed.ElapsedMilliseconds);
                    if (tab.Extension==".odp" || tab.Extension==".pptx" || tab.Extension==".ppt") {
                        string folder=Environment.GetEnvironmentVariable("MODOCS_GUI_DIAGNOSTICS");
                        string name="presentation-close-"+tab.Id.ToString();
                        shell.ExportDiagnosticReport(Path.Combine(folder,name+".txt"));
                        Capture(shell,folder,name);
                        // Preserve the failure and release only the shell's unexpected confirmation.
                        if (dialog!=null && (dialog.Name=="CloseEditor" || dialog.Name=="SaveCopyBeforeClosing"))
                            ((Button)dialog.Controls.Find("cancel",true).Single()).PerformClick();
                    }
                }
            };
            timer.Start();
            bool closed = await shell.CloseDocument(tab);
            Console.WriteLine("{0}: closed={1} error={2}", stage, closed, shell.LastError ?? "(none)");
            Require(closed && tab.IsDisposed && shell.Current == null && !Shell.IsChild(shell.Handle, child), stage + " " + shell.LastError);
        }
    }

    static IEnumerable<Control> Children(Control parent)
    {
        return parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Children(c)));
    }

    static async Task Wait(Func<bool> condition, string stage, int milliseconds = 10000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.ElapsedMilliseconds < milliseconds) await Task.Delay(40);
        Require(condition(), stage);
        Console.WriteLine("ok {0} ({1} ms)", stage.Length > 90 ? stage.Substring(0, 90) : stage, clock.ElapsedMilliseconds);
    }

    static ToolStripItem Item(Shell shell, string label)
    {
        return Children(shell).OfType<ToolStrip>().SelectMany(strip => strip.Items.Cast<ToolStripItem>())
            .Single(item => item.Available && item.Text == label);
    }

    static void Capture(Form shell, string evidence, string name)
    {
        using (var bitmap = new Bitmap(shell.Width, shell.Height))
        using (var graphics = Graphics.FromImage(bitmap)) {
            graphics.CopyFromScreen(shell.Location, Point.Empty, bitmap.Size);
            bitmap.Save(Path.Combine(evidence, name + ".png"));
        }
        Console.WriteLine("Capture {0} | {1}x{2} | DPI {3} | {4} | {5} | {6}",name,
            shell.Width,shell.Height,shell.DeviceDpi,WorkspaceSettings.Read("Language","en"),
            WorkspaceSettings.Read("ThemePalette","ocean"),WorkspaceSettings.Read("Theme","auto"));
    }

    static async Task<Form> OpenSettings(Shell shell)
    {
        shell.BeginInvoke((Action)delegate { Children(shell).OfType<ToolStrip>().SelectMany(strip => strip.Items.OfType<ToolStripButton>())
            .Single(item => item.Text == "Settings" || item.Text == "الإعدادات").PerformClick(); });
        await Wait(() => Application.OpenForms["WorkspaceSettings"] != null, "Open settings");
        return Application.OpenForms["WorkspaceSettings"];
    }

    static ComboBox Choice(Form dialog,string name) { return (ComboBox)dialog.Controls.Find(name,true).Single(); }

    static async Task SetOptions(Shell shell, bool dark, bool arabic, bool remember, bool clear, bool restore = false)
    {
        var dialog = await OpenSettings(shell);
        var boxes = Children(dialog).OfType<CheckBox>().ToArray();
        Require(boxes.Length == 4 && boxes.All(c => c.AccessibilityObject.Name.Length > 0), "Settings accessible names");
        var appearance=Choice(dialog,"theme");
        Require(appearance.AccessibilityObject.Name.Length > 0 && Choice(dialog,"themePalette").AccessibilityObject.Name.Length > 0,"Appearance accessible names");
        appearance.SelectedIndex = dark ? 1 : 0;
        boxes.Single(c => c.Name == "language").Checked = arabic;
        boxes.Single(c => c.Name == "remember").Checked = remember;
        boxes.Single(c => c.Name == "clearRecent").Checked = clear;
        boxes.Single(c => c.Name == "saveTabs").Checked = restore;
        ((Button)dialog.Controls.Find("apply", true).Single()).PerformClick();
        await Wait(() => Application.OpenForms["WorkspaceSettings"] == null, "Apply settings");
    }

    static void CheckHome(Shell shell, bool dark, bool arabic)
    {
        var cards = Children(shell).OfType<TemplateButton>().Where(control => control.Visible).ToArray();
        Require(cards.Length == 4, "Four visible creation choices");
        var first = cards.Single(c => c.Text == (arabic ? "مستند فارغ" : "Blank document"));
        var last = cards.Single(c => c.AccessibleDescription == "PPTX");
        Require((first.Top<last.Top || (first.Top==last.Top && (first.Left>last.Left)==arabic)) &&
            first.RightToLeft==(arabic ? RightToLeft.Yes : RightToLeft.No),"Physical template reading order across wrapped rows");
        Require((shell.BackColor.GetBrightness() < 0.4) == dark, "Visible workspace theme");
        foreach (var card in cards)
            Require(card.CanSelect && card.AccessibilityObject.Name == card.Text &&
                card.AccessibilityObject.Role == AccessibleRole.PushButton, "Keyboard-accessible template button " + card.Text);
        var editors=Children(shell).OfType<DashboardButton>().Where(card=>card.Visible && !(card is TemplateButton)).ToArray();
        Require(editors.Length==6 && editors.All(card=>card.CanSelect && card.AccessibilityObject.Name==card.Text),
            "Dashboard exposes six real editor routes with keyboard-accessible names");
        Require(Item(shell, arabic ? "بحث عن أداة" : "Find a tool").AccessibilityObject.Name.Length > 0, "Accessible command finder");
    }

    static XDocument Part(string path, string name)
    {
        using (var zip = ZipFile.OpenRead(path))
        using (var source = zip.GetEntry(name).Open()) return XDocument.Load(source);
    }

    static async Task Template(Shell shell, string label, string path)
    {
        Console.WriteLine("Open template " + label);
        var tile = Children(shell).OfType<TemplateButton>().Single(b => b.Visible && b.Text == label);
        tile.Focus();
        Require(tile.Focused, "Template keyboard focus");
        Key(Keys.Space);
        await Wait(() => shell.Current != null && !shell.Current.Busy && shell.Current.Child != IntPtr.Zero,
            "Create " + label, 45000);
        var tab = shell.Current;
        Require(Shell.IsChild(tab.Surface.Handle, tab.Child), "Embedded template");
        Require(await shell.SaveDocument(tab, path), "Save template " + shell.LastError);
        await CloseTemplate(shell, tab, "Close saved template");
        Require(await shell.OpenDocument(path), "Reopen template");
        var reopened = shell.Current;
        Require(reopened != null && reopened.Id != tab.Id && reopened.FilePath == path, "Reopened file in a new tab");
        await CloseTemplate(shell, reopened, "Close reopened template");
        Console.WriteLine("Created, saved and reopened " + Path.GetFileName(path));
    }

    static async Task Search(Shell shell, string query, string result)
    {
        Console.WriteLine("Search for " + query);
        shell.Activate();
        var card = Children(shell).OfType<TemplateButton>().First(c => c.Visible);
        card.Focus();
        Key(Keys.K, true);
        await Wait(() => Application.OpenForms["CommandSearch"] != null, "Ctrl+K opened search");
        var dialog = Application.OpenForms["CommandSearch"];
        var field = Children(dialog).OfType<TextBox>().Single();
        var list = Children(dialog).OfType<ListBox>().Single();
        Require(field.Focused && field.AccessibilityObject.Name.Length > 0, "Initial search focus and label");
        field.Text = "zz-no-command";
        Require(list.Items.Count == 0, "Unmatched command");
        field.Text = query;
        Require(list.Items.Count == 1 && list.GetItemText(list.SelectedItem) == result, "Filtered localized command");
        Key(Keys.Down);
        await Wait(() => list.Focused, "Keyboard result navigation");
        Key(Keys.Enter);
        await Wait(() => Application.OpenForms["CommandSearch"] == null, "Execute command");
    }

    static async Task CancelDialogs(Shell shell)
    {
        var card = Children(shell).OfType<TemplateButton>().First(c => c.Visible);
        card.Focus();
        Key(Keys.K, true);
        await Wait(() => Application.OpenForms["CommandSearch"] != null, "Open search for Escape");
        Key(Keys.Escape);
        await Wait(() => Application.OpenForms["CommandSearch"] == null, "Escape dismissed search");
        var dialog = await OpenSettings(shell);
        Choice(dialog,"theme").SelectedIndex = 0;
        Require(shell.BackColor.GetBrightness() >= 0.4, "Preview changed the active workspace before saving");
        Key(Keys.Escape);
        await Wait(() => Application.OpenForms["WorkspaceSettings"] == null, "Escape cancelled settings");
        CheckHome(shell, true, true);
        Require(WorkspaceSettings.Read("Theme", "") == "dark", "Cancelled theme kept saved preference");
    }

    static async Task CheckThemePalettes(Shell shell,string evidence)
    {
        var tab=shell.Current;
        IntPtr handle=tab.Child;
        var editor=tab.Editor;
        var prior=shell.BackColor;
        var dialog=await OpenSettings(shell);
        var palette=Choice(dialog,"themePalette");
        var appearance=Choice(dialog,"theme");
        var workspaceColors=new HashSet<Color>();
        for (int each=0;each<WorkspaceTheme.Choices.Length;each++) {
            palette.SelectedIndex=each;
            var selected=WorkspaceTheme.Choices[each];
            for (int mode=0;mode<3;mode++) {
                appearance.SelectedIndex=mode;
                bool dim=mode==1 || (mode==2 && WorkspaceTheme.IsDark("auto"));
                Require(shell.BackColor==selected.Canvas(dim),"Live theme canvas " + selected.Id);
                Require(WorkspaceTheme.Contrast(selected.AccentText(selected.Card(dim)),selected.Card(dim))>=4.5,
                    "Readable accent for " + selected.Id);
                Require(shell.Current==tab && tab.Child==handle && tab.Editor==editor && Shell.IsChild(shell.Handle,handle),
                    "Theme preview preserves the live editor");
                if(mode==0) workspaceColors.Add(shell.BackColor);
            }
        }
        Require(workspaceColors.Count==4,"Four distinct light workspaces");
        ((Button)dialog.Controls.Find("resetTheme",true).Single()).PerformClick();
        Require(palette.SelectedIndex==0 && appearance.SelectedIndex==2,"Appearance resets to Ocean Automatic");
        Key(Keys.Escape);
        await Wait(()=>Application.OpenForms["WorkspaceSettings"]==null,"Close preview without persisting");
        Require(shell.BackColor==prior,"Preview cancellation restored workspace color");
        dialog=await OpenSettings(shell);
        Choice(dialog,"themePalette").SelectedIndex=2;
        Choice(dialog,"theme").SelectedIndex=0;
        ((Button)dialog.Controls.Find("apply",true).Single()).PerformClick();
        await Wait(()=>Application.OpenForms["WorkspaceSettings"]==null,"Apply Violet");
        Require(WorkspaceSettings.Read("ThemePalette","")=="violet" && shell.BackColor==WorkspaceTheme.Find("violet").LightWorkspace,
            "Theme is stored and applied");
        Capture(shell,evidence,"violet-live-editor");
        Require(tab.Child==handle && tab.Editor==editor,"Apply preserves the editor");
    }

    static bool ShowsFile(Button button, string path)
    {
        return button.Visible && button.Text == Path.GetFileName(path) && Object.Equals(button.Tag,path);
    }

    static void CheckPublisherFooter(Form window,bool arabic)
    {
        const string credit="Mohammed Hussein | iegy.net";
        var footer=Children(window).OfType<WorkspaceFooter>().Single();
        var link=footer.Items.Find("publisherLink",false).Single();
        Require(footer.Visible && footer.TabStop && footer.RightToLeft==(arabic ? RightToLeft.Yes : RightToLeft.No) &&
            link.Available && link.Bounds.Width>0 && link.RightToLeft==RightToLeft.No && link.Text==credit &&
            link.AccessibilityObject.Name==credit && link.AccessibilityObject.Role==AccessibleRole.Link,
            "Visible, bidirectional, keyboard-accessible publisher footer in "+window.Name);
    }

    static async Task CheckHomeDialogs(Shell shell,string evidence)
    {
        var about=Children(shell).OfType<Button>().Single(button=>button.Name=="about");
        shell.BeginInvoke((Action)(()=>about.PerformClick()));
        await Wait(()=>Application.OpenForms["WorkspaceAbout"]!=null,"Open About from Home");
        var dialog=Application.OpenForms["WorkspaceAbout"];
        CheckPublisherFooter(dialog,true);
        await Task.Delay(100);
        Capture(dialog,evidence,"ar-about");
        dialog.Close();
        var settings=await OpenSettings(shell);
        CheckPublisherFooter(settings,true);
        await Task.Delay(100);
        Capture(settings,evidence,"ar-settings");
        Key(Keys.Escape);
        await Wait(()=>Application.OpenForms["WorkspaceSettings"]==null,"Close Settings from keyboard");
    }

    static async Task Exercise(Shell shell, string evidence)
    {
        // The package job uses a disposable runner profile. Check all four combinations.
        foreach (bool arabic in new[] { false, true }) {
            foreach (bool dark in new[] { false, true }) {
                Console.WriteLine("Apply settings dark={0} arabic={1}", dark, arabic);
                await SetOptions(shell, dark, arabic, true, false);
                CheckHome(shell, dark, arabic);
                CheckPublisherFooter(shell,arabic);
                await Task.Delay(150);
                Capture(shell, evidence, (arabic ? "ar" : "en") + (dark ? "-dark" : "-light"));
            }
        }
        await SetOptions(shell,true,true,true,false);
        await CheckHomeDialogs(shell,evidence);
        await CancelDialogs(shell);
        await Search(shell, "الرئيسية", "الرئيسية");
        string notes = Path.Combine(evidence, "minutes.docx");
        string sheet = Path.Combine(evidence, "budget.xlsx");
        string slide = Path.Combine(evidence, "title.pptx");
        await Template(shell, "محضر اجتماع", notes);
        var paragraphs = Part(notes, "word/document.xml").Descendants().Where(x => x.Name.LocalName == "t").Select(x => x.Value);
        Require(new[] { "محضر اجتماع", "جدول الأعمال", "القرارات", "الإجراءات التالية" }.All(paragraphs.Contains), "Writer template contents");
        await SetOptions(shell, false, false, true, false);
        await Search(shell, "Home", "Home");
        await Template(shell, "Expense sheet", sheet);
        Require(Part(sheet, "xl/worksheets/sheet1.xml").Descendants().Any(x => x.Name.LocalName == "f" && x.Value == "SUM(B2:B11)"), "Saved expense formula");
        await Template(shell, "Title slide", slide);
        Require(Part(slide, "ppt/slides/slide1.xml").Descendants().Any(x => x.Name.LocalName == "t" && x.Value == "Presentation title"), "Saved slide title");

        var recent = Children(shell).OfType<Button>().Single(b => ShowsFile(b, notes));
        recent.PerformClick();
        await Wait(() => shell.Current != null && shell.Current.FilePath == notes && !shell.Current.Busy, "Open recent");
        var handle = shell.Current.Child;
        await CheckOfficeLocale(shell.Current,"en-US");
        await CheckTabs(shell,sheet,slide,evidence);
        await CheckThemePalettes(shell,evidence);
        Item(shell, "Favorite").PerformClick();
        await SetOptions(shell, true, true, false, true);
        Require(shell.Current.Child == handle && Shell.IsChild(shell.Handle, handle), "Editor survived theme and RTL change");
        await CheckOfficeLocale(shell.Current,"en-US");
        Require(WorkspaceSettings.Paths("Recent").Length == 0, "Clear history");
        await CloseFavoritePreservingChanges(shell,evidence,notes);
        Require(await shell.OpenDocument(sheet), "Open with disabled history");
        await CheckOfficeLocale(shell.Current,"ar");
        Require(await shell.CloseDocument(shell.Current), "Close with disabled history");
        Require(WorkspaceSettings.Paths("Recent").Length == 0, "Disabled history stayed empty");
        await SetOptions(shell,true,true,false,false,true);
        Require(await shell.OpenDocument(sheet),"Open session spreadsheet");
        TabMenu(shell,"pinTab");
        Require(await shell.OpenDocument(notes),"Open session Writer");
        Console.WriteLine("PASS themes, RTL, templates, search, recent files, favorite and settings.");
    }

    static async Task CloseFavoritePreservingChanges(Shell shell,string evidence,string original)
    {
        var tab=shell.Current;
        var sourceBytes=File.ReadAllBytes(original);
        var close=shell.CloseDocument(tab);
        await Wait(()=>close.IsCompleted || Application.OpenForms["SaveCopyBeforeClosing"]!=null,
            "The Writer close completed or displayed a prompt");
        if(!close.IsCompleted) {
            var dialog=Application.OpenForms["SaveCopyBeforeClosing"];
            var cancel=(Button)dialog.Controls.Find("cancel",true).Single();
            Require(dialog.RightToLeft==RightToLeft.Yes && dialog.RightToLeftLayout &&
                dialog.AcceptButton==cancel && dialog.CancelButton==cancel && cancel.Text=="إلغاء" &&
                dialog.Controls.Find("discard",true).Single().Text=="تجاهل التعديلات" &&
                dialog.Controls.Find("confirm",true).Single().Text==WorkspaceText.Get("Save a copy…",true),
                "Arabic Save Copy prompt has mirrored controls and a safe localized default");
            await Task.Delay(100);
            Capture(dialog,evidence,"writer-close-prompt");
            Key(Keys.Escape);
            await Wait(()=>close.IsCompleted,"The Writer close prompt accepted Cancel");
            Require(!await close && shell.Current==tab && Shell.IsChild(shell.Handle,tab.Child),"Cancel kept Writer attached");
            string saved=Path.Combine(evidence,"appearance-save.docx");
            Require(await shell.SaveDocument(tab,saved),"Save protected copy after changing workspace settings " + shell.LastError);
            var source=Part(original,"word/document.xml");
            var output=Part(saved,"word/document.xml");
            foreach(string element in new[]{"t","pStyle","rPr"}) {
                var before=source.Descendants().Where(value=>value.Name.LocalName==element).Select(value=>value.ToString(SaveOptions.DisableFormatting));
                var after=output.Descendants().Where(value=>value.Name.LocalName==element).Select(value=>value.ToString(SaveOptions.DisableFormatting));
                Require(before.SequenceEqual(after),"Saved copy preserves Writer content and styles after workspace changes: " + element);
            }
            close=shell.CloseDocument(tab);
            await Wait(()=>close.IsCompleted,"Close Writer after saving the protected copy");
        }
        Require(await close && tab.IsDisposed,"Close favorite after changing settings " + shell.LastError);
        Require(sourceBytes.SequenceEqual(File.ReadAllBytes(original)),"Workspace changes and the save prompt preserved the original");
    }

    static void TabMenu(Shell shell,string action)
    {
        var menu=Children(shell).OfType<ToolStrip>().SelectMany(strip=>strip.Items.OfType<ToolStripDropDownButton>())
            .Single(button=>button.Text=="Tabs" || button.Text=="التبويبات");
        menu.ShowDropDown();
        var item=menu.DropDownItems.Find(action,false).Single();
        Require(item.Enabled,"Available tab action " + action);
        item.PerformClick();
        menu.HideDropDown();
    }

    static async Task CheckTabs(Shell shell,string sheet,string slides,string evidence)
    {
        var host=Children(shell).OfType<DocumentHost>().Single();
        var writer=shell.Current;
        var handle=writer.Child;
        await CheckWorkspaceView(shell,writer,evidence);
        Require(await shell.OpenDocument(sheet),"Open Calc for tab operations");
        var calc=shell.Current;
        Require(await shell.OpenDocument(slides),"Open Impress for tab operations");
        var presentation=shell.Current;
        IntPtr slideHandle=presentation.Child;
        TabMenu(shell,"pinTab");
        Require(host.IsPinned(presentation) && host.Pages[0]==presentation && shell.Current==presentation,"Pin keeps the same active editor and moves only the header");
        var strip=Children(host).OfType<ToolStrip>().Single(item=>item.AccessibleRole==AccessibleRole.PageTabList);
        Capture(shell,evidence,"tab-strip-before-drag");
        await DragTab(strip,writer,calc);
        await Wait(()=>host.Pages[2]==writer,"Drag places Writer after Calc");
        Require(writer.Child==handle && presentation.Child==slideHandle,"Reorder leaves native children attached");
        TabMenu(shell,"vertical");
        Require(strip.Dock==DockStyle.Left && Shell.IsChild(host.Handle,slideHandle),"Vertical tab strip keeps editor ancestry");
        await Task.Delay(150);
        Capture(shell,evidence,"vertical-tabs");
        TabMenu(shell,"horizontal");
        Require(strip.Dock==DockStyle.Top && WorkspaceSettings.Read("TabLayout","")=="horizontal","Return to horizontal tabs");
        host.SelectPage(presentation);
        TabMenu(shell,"unpinTab");
        Require(!host.IsPinned(presentation),"Unpin from the tab menu");
        shell.BeginInvoke((Action)delegate { TabMenu(shell,"findTab"); });
        await Wait(()=>Application.OpenForms["TabSearch"]!=null,"Open tab search");
        var search=Application.OpenForms["TabSearch"];
        Children(search).OfType<TextBox>().Single().Text=Path.GetFileName(writer.FilePath);
        Require(Children(search).OfType<ListBox>().Single().Items.Count==1,"Tab search filters open documents");
        Key(Keys.Enter);
        await Wait(()=>shell.Current==writer && Application.OpenForms["TabSearch"]==null,"Tab search selected Writer");
        Require(writer.Child==handle,"Tab search did not replace Writer");
        TabMenu(shell,"closeOthers");
        await Wait(()=>host.Pages.Count==1 && calc.IsDisposed && presentation.IsDisposed,"Close others retained Writer");
        Key(Keys.T,true,true);
        await Wait(()=>host.Pages.Count==2 && !shell.Current.Busy,"Reopen the last closed file");
        Require(shell.Current.FilePath==sheet,"Reopen resolved the last closed Calc path");
        var close=TabHeader(strip,shell.Current).Close;
        Require(close.Enabled && close.AccessibilityObject.Name.Contains("Close tab"),"Visible accessible close action");
        close.PerformClick();
        await Wait(()=>shell.Current==writer && host.Pages.Count==1,"Close reopened tab from its header");
        Require(writer.Child==handle,"Closing from the rail preserves Writer");

        Require(await shell.OpenDocument(null),"Open a tab for the dirty close check");
        var dirty=shell.Current;
        await TypeWriter(shell,dirty,"Keep this edit");
        await Wait(()=>dirty.Dirty,"Dirty tab ready for an inline close");
        shell.BeginInvoke((Action)delegate { TabHeader(strip,dirty).Close.PerformClick(); });
        await Wait(()=>Application.OpenForms["SaveCopyBeforeClosing"]!=null,"Inline close asks before discarding edits");
        var prompt=Application.OpenForms["SaveCopyBeforeClosing"];
        ((Button)prompt.Controls.Find("cancel",true).Single()).PerformClick();
        await Wait(()=>!dirty.Busy,"Cancel the inline close");
        Require(host.Pages.Contains(dirty) && dirty.Dirty,"Cancel preserves the dirty document");
        string saved=Path.Combine(evidence,"inline-close-preserved.docx");
        Require(await shell.SaveDocument(dirty,saved) && await shell.CloseDocument(dirty),"Save the edit kept by cancellation");
        Console.WriteLine("PASS pin, reorder, vertical layout, tab search, close others and reopen.");
    }

    static DocumentTabHeader TabHeader(ToolStrip strip,DocumentTab page)
    {
        return strip.Items.OfType<DocumentTabHeader>().Single(item=>item.Tag==page);
    }

    static void ClickInlineTabClose(ToolStrip strip,DocumentTab page)
    {
        var header=TabHeader(strip,page);
        var bounds=header.Close.Bounds;
        var point=header.Strip.PointToScreen(new Point(bounds.Left+bounds.Width/2,bounds.Top+bounds.Height/2));
        Require(WindowFromPoint(point)==header.Strip.Handle && SetCursorPos(point.X,point.Y),
            "Point to the selected tab header's inline close control");
        mouse_event(2,0,0,0,UIntPtr.Zero);
        mouse_event(4,0,0,0,UIntPtr.Zero);
    }

    static Task DragTab(ToolStrip strip,DocumentTab from,DocumentTab after)
    {
        var source=TabHeader(strip,from);
        var target=TabHeader(strip,after);
        bool vertical=strip.Dock!=DockStyle.Top;
        bool rtl=strip.RightToLeft==RightToLeft.Yes;
        var start=source.Strip.PointToScreen(new Point(source.Label.Bounds.Left+source.Label.Width/2,
            source.Label.Bounds.Top+source.Label.Height/2));
        var destination=vertical ? new Point(target.Bounds.Left+target.Width/2,target.Bounds.Bottom-5) :
            new Point(rtl ? target.Bounds.Left+5 : target.Bounds.Right-5,target.Bounds.Top+target.Height/2);
        var end=strip.PointToScreen(destination);
        var hitStart=WindowFromPoint(start);
        var hitEnd=WindowFromPoint(end);
        var host=strip.Parent;
        Console.WriteLine("Tab drag geometry: form={0} host={1} strip={2} visible={3} dock={4} RTL={5} DPI={6} HWND={7}",
            strip.FindForm().Bounds,host.Bounds,strip.RectangleToScreen(strip.ClientRectangle),strip.Visible,
            strip.Dock,strip.RightToLeft,strip.DeviceDpi,strip.Handle);
        Console.WriteLine("Drag source={0}/{1} point={2} hit={3} target={4}/{5} point={6} hit={7} sameAsStrip={8}/{9}",
            source.Bounds,source.Placement,start,hitStart,target.Bounds,target.Placement,end,hitEnd,
            hitStart==strip.Handle,hitEnd==strip.Handle);
        WriteWindowGeometry("strip",strip.Handle);
        WriteWindowGeometry("source hit",hitStart);
        if(hitEnd!=hitStart) WriteWindowGeometry("target hit",hitEnd);
        var visibleChrome=Children(strip.FindForm()).OfType<ToolStrip>()
            .Where(bar=>bar.Visible && (bar.AccessibleName==WorkspaceText.Get("Workspace navigation",rtl) ||
                bar.AccessibleName==WorkspaceText.Get("Contextual ribbon",rtl))).ToArray();
        var stripArea=strip.RectangleToScreen(strip.ClientRectangle);
        foreach(var bar in visibleChrome) WriteWindowGeometry(bar.AccessibleName,bar.Handle);
        Require(visibleChrome.All(bar=>!stripArea.IntersectsWith(bar.RectangleToScreen(bar.ClientRectangle))),
            "Document rail does not overlap workspace header or ribbon");
        Require(strip.Visible && source.Placement==ToolStripItemPlacement.Main && target.Placement==ToolStripItemPlacement.Main &&
            (hitStart==strip.Handle || Shell.IsChild(strip.Handle,hitStart)) &&
            (hitEnd==strip.Handle || Shell.IsChild(strip.Handle,hitEnd)),"Visible tab headers own both pointer hit points");
        Require(SetCursorPos(start.X,start.Y),"Move pointer to Writer tab");
        var dragSize=SystemInformation.DragSize;
        int threshold=(vertical ? dragSize.Height : dragSize.Width)+4;
        var across=vertical ? new Point(start.X,start.Y+Math.Sign(end.Y-start.Y)*threshold) :
            new Point(start.X+Math.Sign(end.X-start.X)*threshold,start.Y);
        Console.WriteLine("Start hardware-style tab drag");
        mouse_event(0x0002,0,0,0,UIntPtr.Zero);
        // Windows enters its OLE drag loop on the UI thread. Release the pointer
        // from a worker so release does not wait for the UI drag loop to finish.
        return Task.Run(delegate {
            try {
                System.Threading.Thread.Sleep(80);
                Require(SetCursorPos(across.X,across.Y),"Cross tab drag threshold");
                System.Threading.Thread.Sleep(120);
                Require(SetCursorPos(end.X,end.Y),"Move pointer past the target's logical midpoint");
                System.Threading.Thread.Sleep(120);
            } finally {
                mouse_event(0x0004,0,0,0,UIntPtr.Zero);
                Console.WriteLine("Released hardware-style tab drag");
            }
        });
    }

    static void WriteWindowGeometry(string label,IntPtr hwnd)
    {
        var windowClass=new System.Text.StringBuilder(128);
        var caption=new System.Text.StringBuilder(128);
        WindowRect rect;
        GetClassName(hwnd,windowClass,windowClass.Capacity);
        GetWindowText(hwnd,caption,caption.Capacity);
        GetWindowRect(hwnd,out rect);
        var managed=Control.FromHandle(hwnd);
        const uint previousInZOrder=3,nextInZOrder=2;
        Console.WriteLine("{0}: handle={1} class={2} title={3} accessible={4} rect={5},{6},{7},{8} parent={9} zPrev={10} zNext={11}",
            label,hwnd,windowClass,caption,managed==null ? "" : managed.AccessibleName,
            rect.Left,rect.Top,rect.Right,rect.Bottom,GetParent(hwnd),GetWindow(hwnd,previousInZOrder),GetWindow(hwnd,nextInZOrder));
    }

    static void CheckArabicCommandDescriptions(Shell shell,DocumentHost host)
    {
        var active=shell.Current;
        var ribbon=Children(shell).OfType<ToolStrip>()
            .Single(bar=>bar.AccessibleName==WorkspaceText.Get("Contextual ribbon",true));
        foreach(var command in new[]{new[]{"new","جديد","إنشاء مستند جديد","Ctrl+N"},
            new[]{"open","فتح…","فتح مستند محلي","Ctrl+O"},new[]{"save","حفظ","حفظ المستند الحالي","Ctrl+S"}}) {
            var button=ribbon.Items.Find(command[0],false).Single();
            Require(button.Text==command[1] && button.AccessibilityObject.Name==command[1] &&
                button.AccessibleDescription==command[2] && button.ToolTipText==command[2]+" ("+command[3]+")",
                "Arabic main toolbar label, tooltip and accessible description for "+command[0]);
        }
        var review=ribbon.Items.OfType<ToolStripDropDownButton>().Single(item=>item.Text==WorkspaceText.Get("Review changes",true));
        Require(review.ToolTipText==review.Text && review.AccessibleDescription==review.Text,
            "Writer review descriptions change with the workspace language");
        foreach (var page in host.Pages) {
            host.SelectPage(page);
            string menu=page.Extension==".docx" ? "writerFormatting" :
                page.Extension==".xlsx" ? "calcFormatting" : "slideFormatting";
            string expected=WorkspaceText.Get(page.Extension==".docx" ? "Formatting" :
                page.Extension==".xlsx" ? "Sheet tools" : "Slide tools",true);
            var item=ribbon.Items.Find(menu,false).Single();
            Require(item.Text==expected && item.AccessibilityObject.Name==expected &&
                item.AccessibleDescription==expected && item.ToolTipText==expected,
                "Arabic contextual menu metadata for "+page.Extension);
        }
        host.SelectPage(active);
    }

    static void ClickLanguageItem(ToolStripItem item)
    {
        var owner=item.GetCurrentParent();
        Point point=owner.PointToScreen(new Point(item.Bounds.Left+item.Width/2,item.Bounds.Top+item.Height/2));
        Require(WindowFromPoint(point)==owner.Handle && SetCursorPos(point.X,point.Y),
            "Hit-test the visible language control");
        mouse_event(2,0,0,0,UIntPtr.Zero);
        mouse_event(4,0,0,0,UIntPtr.Zero);
    }

    static ToolStripButton FindLanguageButton(Shell shell)
    {
        return Children(shell).OfType<ToolStrip>().Where(strip=>strip.Visible)
            .SelectMany(strip=>strip.Items.OfType<ToolStripButton>())
            .FirstOrDefault(item=>item.Available && (item.Name=="language" || item.Name=="homeLanguage"));
    }

    static async Task SwitchLanguage(Shell shell, string evidence, bool toArabic, string stage)
    {
        var host=Children(shell).OfType<DocumentHost>().Single();
        var rail=Children(host).OfType<ToolStrip>().Single(strip=>strip.AccessibleRole==AccessibleRole.PageTabList);
        bool vertical=rail.Dock!=DockStyle.Top;
        var pages=host.Pages.ToArray();
        var handles=pages.Select(page=>page.Child).ToArray();
        var surfaces=pages.Select(page=>page.Surface.Handle).ToArray();
        var editors=pages.Select(page=>page.Editor).ToArray();
        var dirty=pages.Select(page=>page.Dirty).ToArray();
        var active=host.Selected;
        var button=FindLanguageButton(shell);
        Require(button!=null,"Find the visible language button at "+stage);
        if (button.Placement==ToolStripItemPlacement.Overflow) button.Owner.OverflowButton.ShowDropDown();
        var direction=toArabic ? RightToLeft.Yes : RightToLeft.No;
        string trace=Path.Combine(evidence,"language-events.log");
        Action<string> log=value=>File.AppendAllText(trace,DateTime.UtcNow.ToString("O")+" "+stage+" "+value+Environment.NewLine);
        var controls=new List<Control>{button.Owner,rail,host};
        if (active!=null) controls.Add(active.Surface);
        EventHandler rtl=(sender,args)=>log(((Control)sender).GetType().Name+" direction changed");
        EventHandler destroyed=(sender,args)=>log(((Control)sender).GetType().Name+" handle destroyed");
        EventHandler created=(sender,args)=>log(((Control)sender).GetType().Name+" handle created");
        EventHandler sized=(sender,args)=>log(((Control)sender).GetType().Name+" size changed");
        EventHandler clicked=(sender,args)=>log("click handlers reached the probe");
        button.Click+=clicked;
        foreach (var control in controls) {
            control.RightToLeftChanged+=rtl;
            control.HandleDestroyed+=destroyed;
            control.HandleCreated+=created;
            control.SizeChanged+=sized;
        }
        try {
            log("click "+button.Text);
            using (var watchdog=new System.Threading.Timer(delegate {
                log("switch deadline elapsed");
                File.WriteAllText(Path.Combine(evidence,"language-watchdog.txt"),shell.DiagnosticReport);
            },null,TimeSpan.FromSeconds(12),System.Threading.Timeout.InfiniteTimeSpan)) {
                ClickLanguageItem(button);
                await Wait(()=>WorkspaceSettings.Read("Language","")==(toArabic ? "ar" : "en") &&
                    rail.RightToLeft==direction && FindLanguageButton(shell)!=null &&
                    FindLanguageButton(shell).Text==WorkspaceText.Get("العربية",toArabic),"Language switch "+stage);
                log("switch complete");
            }
        } finally {
            button.Click-=clicked;
            foreach (var control in controls) {
                control.RightToLeftChanged-=rtl;
                control.HandleDestroyed-=destroyed;
                control.HandleCreated-=created;
                control.SizeChanged-=sized;
            }
        }
        CheckPublisherFooter(shell,toArabic);
        Require(rail.Dock==(vertical ? (toArabic ? DockStyle.Right : DockStyle.Left) : DockStyle.Top),
            "Retain the tab rail layout and mirror it in the selected direction");
        Require(host.Selected==active && host.Pages.SequenceEqual(pages),"Retain tab order and active document");
        for(int i=0;i<pages.Length;i++) {
            Require(pages[i].Child==handles[i] && pages[i].Surface.Handle==surfaces[i] &&
                pages[i].Editor==editors[i] && pages[i].Dirty==dirty[i] &&
                Shell.IsChild(surfaces[i],handles[i]),"Retain each embedded editor and its edit state");
        }
        if (active!=null) await CheckOfficeLocale(active,active.Editor.OfficeLocale);
    }

    static async Task CloseLanguageDocument(Shell shell,DocumentTab page,string evidence)
    {
        string extension=page.Extension;
        var uiThread=System.Threading.Thread.CurrentThread;
        var host=Children(shell).OfType<DocumentHost>().Single();
        var rail=host.Controls.OfType<ToolStrip>().Single();
        var header=rail.Items.OfType<DocumentTabHeader>().Single(item=>item.Tag==page);
        var home=Children(shell).OfType<Panel>().First(panel=>panel.AutoScroll);
        var container=page.Parent;
        string eventPath=Path.Combine(evidence,"language-close-events.log");
        Action<string> log=message=>File.AppendAllText(eventPath,DateTime.UtcNow.ToString("O")+
            " "+extension+" "+message+Environment.NewLine);
        ControlEventHandler pageRemoved=(sender,args)=>log("document surface removed");
        ControlEventHandler homeRemoved=(sender,args)=>log("previous Home removed");
        ControlEventHandler homeAdded=(sender,args)=>log("new Home added");
        EventHandler homeVisibility=(sender,args)=>log("Home visible="+home.Visible);
        EventHandler tabDisposed=(sender,args)=>log("document header disposed");
        using (var watchdog=new System.Threading.Timer(delegate {
            File.WriteAllText(Path.Combine(evidence,"language-close-watchdog.txt"),shell.DiagnosticReport);
            string stackPath=Path.Combine(evidence,"language-close-stack.txt");
            try {
                StackTrace stack;
                // The .NET Framework debugger API can sample a suspended
                // thread in this diagnostic process. Resume before formatting.
#pragma warning disable 618
                uiThread.Suspend();
                try { stack=new StackTrace(uiThread,false); }
                finally { uiThread.Resume(); }
#pragma warning restore 618
                File.WriteAllText(stackPath,stack.ToString());
            } catch (Exception ex) { File.WriteAllText(stackPath,ex.ToString()); }
        },null,TimeSpan.FromSeconds(18),System.Threading.Timeout.InfiniteTimeSpan)) {
            container.ControlRemoved+=pageRemoved;
            home.ControlRemoved+=homeRemoved;
            home.ControlAdded+=homeAdded;
            home.VisibleChanged+=homeVisibility;
            header.Disposed+=tabDisposed;
            try {
                log("close requested");
                Console.WriteLine("Close language case "+extension);
                Require(await shell.CloseDocument(page) && page.IsDisposed,
                    "Close the "+extension+" language case");
                Console.WriteLine("Closed language case "+extension);
            } finally {
                container.ControlRemoved-=pageRemoved;
                home.ControlRemoved-=homeRemoved;
                home.ControlAdded-=homeAdded;
                home.VisibleChanged-=homeVisibility;
                header.Disposed-=tabDisposed;
            }
        }
    }

    static async Task CheckLanguageSwitch(Shell shell,string evidence,string fixtures,bool startedArabic)
    {
        Console.WriteLine("Language switch start: {0}, {1} memory",startedArabic ? "Arabic" : "English",
            shell.LowMemory ? "low" : "standard");
        var paths=new[]{"writer.docx","calc.xlsx","impress.pptx"}.Select(name=>Path.Combine(fixtures,name)).ToArray();
        var original=paths.Select(File.ReadAllBytes).ToArray();
        foreach (var path in paths.Take(2)) {
            Require(await shell.OpenDocument(path),"Open the no-switch control "+Path.GetFileName(path));
            await CloseLanguageDocument(shell,shell.Current,evidence);
        }
        Console.WriteLine("PASS Writer and Calc close without switching");
        bool homeAvailable=FindLanguageButton(shell)!=null;
        if (homeAvailable) {
            await SwitchLanguage(shell,evidence,!startedArabic,"home-away");
            await SwitchLanguage(shell,evidence,startedArabic,"home-back");
            Capture(shell,evidence,"home-language");
        } else Console.WriteLine("No language command is visible on Home");
        foreach (var path in paths) {
            Require(await shell.OpenDocument(path),"Open "+Path.GetFileName(path));
            var page=shell.Current;
            await SwitchLanguage(shell,evidence,!startedArabic,page.Extension+"-away");
            await SwitchLanguage(shell,evidence,startedArabic,page.Extension+"-back");
            await CloseLanguageDocument(shell,page,evidence);
        }
        Require(await shell.OpenDocument(paths[0]),"Open Writer for unsaved-edit case");
        var writer=shell.Current;
        const string marker="Locale edit";
        await TypeWriter(shell,writer,marker,true);
        Require((await ReadLegacyWriter(writer,evidence,fixtures,"before-switch-edit")).Contains(marker),
            "The intended edit is present in the live Writer model before switching");
        Require(await shell.OpenDocument(paths[1]) && await shell.OpenDocument(paths[2]),"Open Calc and Impress beside dirty Writer");
        TabMenu(shell,"vertical");
        shell.Size=new Size(860,620);
        await Task.Delay(120);
        await SwitchLanguage(shell,evidence,!startedArabic,"mixed-dirty-inactive");
        var host=Children(shell).OfType<DocumentHost>().Single();
        host.SelectPage(writer);
        await SwitchLanguage(shell,evidence,startedArabic,"mixed-dirty-active");
        Require(writer.Dirty,"Preserve the unsaved Writer edit");
        Capture(shell,evidence,"dirty-language");
        string saved=Path.Combine(evidence,"language-edited.docx");
        Require(await shell.SaveDocument(writer,saved),"Read back the preserved edit");
        Require(Part(saved,"word/document.xml").Root.Value.Contains(marker),"The unsaved text survives the language switches");
        foreach (var page in host.Pages.ToArray())
            await CloseLanguageDocument(shell,page,evidence);
        Require(host.Pages.Count==0 && host.Selected==null,"Return to Home after closing the language test files");
        Require(paths.Select((path,index)=>original[index].SequenceEqual(File.ReadAllBytes(path))).All(same=>same),
            "Preserve all original files");
        Require(homeAvailable,"The language command is available on Home");
        await SwitchLanguage(shell,evidence,!startedArabic,"home-before-restart");
    }

    static async Task CheckTabLayoutAfterLocaleSwitch(Shell shell,string evidence,string fixtures)
    {
        CheckPublisherFooter(shell,WorkspaceSettings.Read("Language","ar")=="ar");
        if(Environment.GetEnvironmentVariable("MODOCS_R10_TAB_CLOSE")=="true") {
            foreach(var item in new[]{new[]{"blank","docx"},new[]{"sheet","xlsx"},new[]{"presentation","pptx"}}) {
                Require(await shell.OpenDocument(null,item[0]),"Open the fresh Arabic editor for "+item[1]);
                var page=shell.Current;
                await CheckOfficeLocale(page,"ar");
                Capture(shell,evidence,"native-ar-"+item[1]);
                Require(await shell.CloseDocument(page),"Close the fresh Arabic editor for "+item[1]);
            }
        }
        await SetOptions(shell,false,false,true,false);
        Require(await shell.OpenDocument(Path.Combine(fixtures,"writer.docx")),"Open Writer after the locale switch");
        var writer=shell.Current;
        Require(await shell.OpenDocument(Path.Combine(fixtures,"calc.xlsx")),"Open Calc for pointer reorder");
        var calc=shell.Current;
        Require(await shell.OpenDocument(Path.Combine(fixtures,"impress.pptx")),"Open Slides for the pinned group");
        var slides=shell.Current;
        var handles=new[]{writer.Child,calc.Child,slides.Child};
        var host=Children(shell).OfType<DocumentHost>().Single();
        var strip=Children(host).OfType<ToolStrip>().Single(bar=>bar.AccessibleRole==AccessibleRole.PageTabList);
        TabMenu(shell,"pinTab");
        foreach (bool rtl in new[]{false,true}) {
            if(rtl) {
                await shell.Command("language");
                CheckArabicCommandDescriptions(shell,host);
            }
            foreach (bool vertical in new[]{false,true}) {
                if (vertical!=(strip.Dock!=DockStyle.Top)) TabMenu(shell,vertical ? "vertical" : "horizontal");
                shell.Size=new Size(640,420);
                await Task.Delay(120);
                Require(strip.Dock==(vertical ? (rtl ? DockStyle.Right : DockStyle.Left) : DockStyle.Top) &&
                    strip.RightToLeft==(rtl ? RightToLeft.Yes : RightToLeft.No),"Native rail orientation and direction");
                foreach (var page in host.Pages) {
                    var header=TabHeader(strip,page);
                    var close=header.Close;
                    string name=String.Format(WorkspaceText.Get("Close tab {0}",rtl),page.Title);
                    Require(header.Placement==ToolStripItemPlacement.Main && close.Available &&
                        close.AccessibilityObject.Name==name && close.AccessibleDescription==name && close.ToolTipText==name,
                        "Each visible tab exposes its localized inline close action");
                    Require(rtl ? close.Bounds.Right<=header.Label.Bounds.Left :
                        close.Bounds.Left>=header.Label.Bounds.Right,"Close trails its own title in the current direction");
                }
                var a=host.Pages[1];
                var b=host.Pages[2];
                Require(host.Pages[0]==slides && host.IsPinned(slides),"Pinned group remains first");
                Capture(shell,evidence,(rtl ? "ar" : "en")+(vertical ? "-vertical" : "-horizontal")+"-before-drag");
                await DragTab(strip,a,b);
                await Wait(()=>host.Pages[1]==b && host.Pages[2]==a,"Real pointer reorders only the unpinned tabs");
                Require(writer.Child==handles[0] && calc.Child==handles[1] && slides.Child==handles[2] &&
                    handles.All(hwnd=>Shell.IsChild(host.Handle,hwnd)),"Reorder preserves each attached native editor");
                Console.WriteLine("PASS native reorder {0}/{1} and preserved editor ancestry",rtl ? "RTL" : "LTR",
                    vertical ? "vertical" : "horizontal");
            }
        }
        var active=shell.Current;
        string inactivePath=Path.Combine(evidence,"inactive-close-source.txt");
        File.WriteAllText(inactivePath,"Keep the inactive source");
        byte[] untouched=File.ReadAllBytes(inactivePath);
        Require(await shell.OpenDocument(inactivePath),"Open the inactive close fixture");
        var inactive=shell.Current;
        host.SelectPage(active);
        ClickInlineTabClose(strip,inactive);
        await Wait(()=>inactive.IsDisposed,"Inline close targets the inactive tab");
        Require(shell.Current==active && untouched.SequenceEqual(File.ReadAllBytes(inactivePath)),
            "Closing an inactive tab keeps the active editor and input file");
        string dirtyPath=Path.Combine(evidence,"active-close-source.docx");
        File.Copy(Path.Combine(fixtures,"writer.docx"),dirtyPath);
        byte[] dirtySource=File.ReadAllBytes(dirtyPath);
        Require(await shell.OpenDocument(dirtyPath),"Open the active dirty-close fixture");
        var dirty=shell.Current;
        await TypeWriter(shell,dirty," — تعديل");
        await Wait(()=>dirty.Dirty,"Active Writer tab records its unsaved edit");
        ClickInlineTabClose(strip,dirty);
        await Wait(()=>Application.OpenForms["SaveCopyBeforeClosing"]!=null,"Active inline close asks about unsaved edits");
        var dirtyPrompt=Application.OpenForms["SaveCopyBeforeClosing"];
        var cancelClose=(Button)dirtyPrompt.Controls.Find("cancel",true).Single();
        Require(cancelClose.Text==WorkspaceText.Get("Cancel",true),"Arabic inline close cancellation");
        cancelClose.PerformClick();
        await Wait(()=>!dirty.Busy && Application.OpenForms["SaveCopyBeforeClosing"]==null,"Cancel the active inline close");
        Require(shell.Current==dirty && dirty.Dirty && dirtySource.SequenceEqual(File.ReadAllBytes(dirtyPath)),
            "Cancelling the active inline close keeps the edit and protects the original");
        foreach(var page in host.Pages.ToArray()) {
            var source=page.FilePath;
            byte[] original=File.ReadAllBytes(source);
            var close=shell.CloseDocument(page);
            await Wait(()=>close.IsCompleted || Application.OpenForms["SaveCopyBeforeClosing"]!=null,
                "Close the synthetic layout fixture or show its protected prompt");
            if(!close.IsCompleted) {
                var prompt=Application.OpenForms["SaveCopyBeforeClosing"];
                var discard=(Button)prompt.Controls.Find("discard",true).Single();
                var cancel=(Button)prompt.Controls.Find("cancel",true).Single();
                Require(prompt.AcceptButton==cancel && prompt.CancelButton==cancel &&
                    discard.Text==WorkspaceText.Get("Discard changes",true),"Expected safe Arabic save-copy prompt for synthetic fixture");
                Capture(prompt,evidence,"ar-layout-fixture-discard-"+page.Id);
                discard.PerformClick();
            }
            Require(await close && page.IsDisposed && original.SequenceEqual(File.ReadAllBytes(source)),
                "Closing the synthetic layout fixture preserves its bytes");
        }
        Console.WriteLine("PASS native pointer tab reorder in both directions and orientations after Arabic startup.");
    }

    static async Task CheckWorkspaceView(Shell shell,DocumentTab document,string evidence)
    {
        var view=Children(shell).OfType<ToolStrip>().SelectMany(strip=>strip.Items.OfType<ToolStripDropDownButton>())
            .Single(item=>item.Text=="View");
        Action<string> choose=delegate(string name) {
            view.ShowDropDown();
            view.DropDownItems.Find(name,false).Single().PerformClick();
            view.HideDropDown();
        };
        var handle=document.Child;
        var bounds=shell.Bounds;
        var ribbon=Children(shell).OfType<ToolStrip>().Single(strip=>strip.AccessibleName=="Contextual ribbon");
        choose("compactRibbon");
        Require(Item(shell,"Open…").DisplayStyle==ToolStripItemDisplayStyle.Image,"Compact ribbon exposes icon command");
        choose("compactRibbon");
        Require(Item(shell,"Open…").DisplayStyle==ToolStripItemDisplayStyle.ImageAndText,"Expanded ribbon restores labels");
        choose("navigationPanel");choose("propertiesPanel");
        var list=Children(shell).OfType<ListBox>().Single(control=>control.AccessibleName=="Open document navigation");
        var path=Children(shell).OfType<TextBox>().Single(control=>control.AccessibleName=="Document path");
        Require(list.Visible && list.SelectedItem==document && path.Visible && path.Text==document.FilePath,"Live navigation and document properties");
        await Task.Delay(150);
        Capture(shell,evidence,"workspace-panels");
        choose("navigationPanel");choose("propertiesPanel");
        Require(!list.Visible && !path.Visible,"Panels collapse independently");
        choose("fullScreen");
        Require(shell.Bounds==Screen.FromHandle(shell.Handle).Bounds && document.Child==handle && Shell.IsChild(shell.Handle,handle),"Fullscreen preserves the editor");
        choose("fullScreen");
        Require(shell.Bounds==bounds && document.Child==handle,"Fullscreen restores window bounds");
        choose("distractionFree");
        Require(!ribbon.Visible && document.Child==handle && Shell.IsChild(shell.Handle,handle),"Distraction-free preserves the editor");
        // Dispatch the same command bound to the shell and embedded-editor keyboard shortcuts.
        shell.WorkspaceViewCommand("distractionFree");
        Require(ribbon.Visible && document.Child==handle,"Leaving distraction-free restores controls");
    }

    static async Task Restart(Shell shell, string evidence)
    {
        CheckHome(shell, true, true);
        Require(WorkspaceSettings.Read("ThemePalette", "") == "violet" && shell.BackColor == WorkspaceTheme.Find("violet").Canvas(true),
            "Fresh process restored Violet and Dark");
        string notes = Path.Combine(evidence, "minutes.docx");
        Require(shell.Current==null,"Workspace is restored only on request");
        var host=Children(shell).OfType<DocumentHost>().Single();
        TabMenu(shell,"restoreTabs");
        await Wait(()=>host.Pages.Count==2 && host.Pages.All(page=>!page.Busy) && shell.Current.FilePath==notes,"Restore recent workspace on demand",45000);
        Require(host.IsPinned(host.Pages[0]) && host.Pages[0].FilePath==Path.Combine(evidence,"budget.xlsx"),"Restore pin and tab order");
        TabMenu(shell,"closeAll");
        await Wait(()=>host.Pages.Count==0,"Close all restored tabs");
        var button = Children(shell).OfType<Button>().Single(b => ShowsFile(b, notes));
        button.PerformClick();
        await Wait(() => shell.Current != null && !shell.Current.Busy && shell.Current.FilePath == Path.Combine(evidence,"minutes.docx"), "Reopen persisted favorite");
        Item(shell, "إزالة من المفضلة").PerformClick();
        Require(await shell.CloseDocument(shell.Current), "Close favorite");
        Require(!Children(shell).OfType<Button>().Any(b => ShowsFile(b, notes)), "Removed favorite while history disabled");
        Console.WriteLine("PASS fresh process restored theme, language, history policy and favorite.");
    }

    static async Task CheckOfficeLocale(DocumentTab tab,string expected)
    {
        var result=await tab.Editor.Call(new { cmd="ui_locale",tab=tab.Id });
        string actual=(string)result["locale"];
        Require(String.Equals(actual,expected,StringComparison.OrdinalIgnoreCase),"Native Office UI locale " + actual + " expected " + expected);
        string tooltip=(string)result["line_spacing_tooltip"];
        Require(tooltip==(expected=="ar" ? "اضبط تباعد الأسطر" : "Set Line Spacing"),"Localized native line spacing tooltip metadata: " + tooltip);
        Console.WriteLine("PASS embedded Office interface locale " + actual + " and line spacing tooltip metadata: " + tooltip);
    }

    static int CheckGlyphs(Bitmap reference, Bitmap actual, Rectangle region) {
        int pixels = 0, matched = 0;
        for (int y = region.Top; y < region.Bottom; y++) {
            for (int x = region.Left; x < region.Right; x++) {
                if (reference.GetPixel(x,y).R >= 150) continue;
                pixels++;
                bool hit = false;
                for (int dy = -1; dy <= 1 && !hit; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        if (actual.GetPixel(x + dx,y + dy).R < 200) { hit = true; break; }
                if (hit) matched++;
            }
        }
        Require(pixels > 100 && matched >= 0.9 * pixels, "Glyph reference mismatch: " + matched + "/" + pixels);
        return matched;
    }

    static async Task CheckBilingual(Shell shell, string evidence, string fixtures) {
        string folder = Path.GetFullPath(Path.Combine(fixtures, "..", "pdf"));
        Require(await shell.OpenDocument(Path.Combine(folder, "bilingual.pdf")), "Open embedded-font bilingual PDF " + shell.LastError);
        var viewer = shell.Current.PdfView;
        var text = Children(viewer).OfType<RichTextBox>().Single();
        Require(text.Text.Contains("مرحبا بالعالم") && text.Text.Contains("MoDocs PDF"), "Logical bilingual page text");
        var image = Children(viewer).OfType<PictureBox>().Single();
        using (var actual = new Bitmap(image.Image))
        using (var reference = new Bitmap(Path.Combine(folder, "reference.png"))) {
            Require(actual.Size == reference.Size, "Independent page size");
            foreach (Rectangle region in new[] {new Rectangle(10,10,220,65),new Rectangle(390,50,160,60)}) {
                Console.WriteLine("Poppler to PDFium glyph coverage: " + CheckGlyphs(reference,actual,region));
                Console.WriteLine("PDFium to Poppler glyph coverage: " + CheckGlyphs(actual,reference,region));
            }
            actual.Save(Path.Combine(evidence, "bilingual-render.png"));
        }
        var canvas = (DocumentCanvas)image.Parent;
        var fit = Children(viewer).OfType<ToolStrip>().Single().Items.Cast<ToolStripItem>()
            .Single(item => item.Text == "Fit page" || item.Text == "ملاءمة للصفحة");
        fit.PerformClick();
        Require(Math.Abs(image.Left*2+image.Width-canvas.ClientSize.Width) < 4 &&
            Math.Abs(image.Top*2+image.Height-canvas.ClientSize.Height) < 4, "PDF centered in fit-page mode");
        // Centers of the first and last logical glyphs in this RTL fixture at 96 DPI.
        int startX = 528 * image.Width / 560, endX = 436 * image.Width / 560;
        int startY = 78 * image.Height / 240, endY = 81 * image.Height / 240;
        PostMessage(image.Handle,0x0201,new IntPtr(1),new IntPtr(startX | (startY << 16)));
        PostMessage(image.Handle,0x0200,new IntPtr(1),new IntPtr(endX | (endY << 16)));
        PostMessage(image.Handle,0x0202,IntPtr.Zero,new IntPtr(endX | (endY << 16)));
        await Wait(() => viewer.SelectedText == "مرحبا بالعالم", "Direct RTL page selection");
        Key(Keys.C,true);
        await Wait(() => Clipboard.GetText() == "مرحبا بالعالم", "Ctrl+C copies logical page selection");
        Children(viewer).OfType<ToolStrip>().Single().Items.Cast<ToolStripItem>()
            .Single(item => item.Text == "Copy" || item.Text == "نسخ").PerformClick();
        Require(Clipboard.GetText() == viewer.SelectedText, "Visible copy action");
        Capture(shell,evidence,"bilingual-pdf");
        // Exercise the same print pages as the preview dialog without sending a physical print.
        using (var print = new PdfPrintDocument(viewer.Snapshot, "MoDocs synthetic")) {
            if (print.PrinterSettings.IsValid) {
                var controller = new PreviewPrintController();
                print.PrintController = controller;
                await Task.Run((Action)print.Print);
                var output = controller.GetPreviewPageInfo();
                Require(output.Length == 1 && output[0].Image.Width > 0, "Print preview contains bilingual page");
                using (var printedPage = output[0].Image)
                using (var raster = new Bitmap(printedPage, new Size(612,792))) raster.Save(Path.Combine(evidence,"print-preview.png"));
                if (PrinterSettings.InstalledPrinters.Cast<string>().Contains("Microsoft Print to PDF")) {
                    print.PrintController = new StandardPrintController();
                    print.PrinterSettings.PrinterName = "Microsoft Print to PDF";
                    print.PrinterSettings.PrintToFile = true;
                    print.PrinterSettings.PrintFileName = Path.Combine(evidence,"virtual-print.pdf");
                    await Task.Run((Action)print.Print);
                    Require(File.Exists(print.PrinterSettings.PrintFileName), "Virtual PDF printer produced output");
                }
            } else Console.WriteLine("Physical/driver preview untested: no default printer on this Windows host");
        }
        Require(await shell.CloseDocument(shell.Current), "Close bilingual PDF");
    }

    // R11: organize, annotate, undo/redo and publish a PDF copy without touching the original.
    static async Task CheckPdfEdits(Shell shell, string evidence, string fixtures) {
        string source = Path.Combine(evidence, "pdf-edit-source.pdf");
        File.Copy(Path.GetFullPath(Path.Combine(fixtures, "..", "windows-writer", "print-range-eight-pages.pdf")), source, true);
        byte[] original = File.ReadAllBytes(source);
        Require(await shell.OpenDocument(source), "Open PDF for editing " + shell.LastError);
        var tab = shell.Current;
        var viewer = tab.PdfView;
        Require(viewer.PageCount == 8 && !viewer.Dirty && !tab.Dirty, "Clean eight-page PDF");
        var bar = Children(viewer).OfType<ToolStrip>().Single();
        foreach (string label in new[] { "Organize pages…", "Highlight", "Add note", "Undo", "Redo", "Save PDF as…" })
            Require(bar.Items.Cast<ToolStripItem>().Any(item => item.Text == label || item.Text == WorkspaceText.Get(label, true)), "PDF command " + label);
        Require(PdfViewer.ParseRanges("1-3، ٤-٨", 8).Count == 2 && PdfViewer.ParseRanges("0-2", 8) == null &&
            PdfViewer.ParseRanges("3-9", 8) == null && PdfViewer.ParseRanges("5-2", 8) == null && PdfViewer.ParseRanges("x", 8) == null, "Page range parsing");

        Require(await viewer.Edit(new { cmd = "rotate", pages = new[] { 1 }, delta = 90 }, 1), "Rotate page 2");
        Require(await viewer.Edit(new { cmd = "move", pages = new[] { 7 }, to = 0 }, 0), "Move page 8 first");
        Require(await viewer.Edit(new { cmd = "delete", pages = new[] { 4 } }, 0), "Delete original page 4");
        Require(viewer.PageCount == 7 && viewer.Dirty && tab.Dirty && tab.Text.StartsWith("* ", StringComparison.Ordinal), "Edited PDF is dirty");
        Require(!await viewer.Edit(new { cmd = "delete", pages = Enumerable.Range(0, 7).ToArray() }, 0) && viewer.PageCount == 7,
            "Deleting every page is refused and rolled back");
        var layout = await viewer.DescribePages();
        Require(Convert.ToInt32(layout[2]["rotation"]) == 90 && layout.Count(p => Convert.ToInt32(p["rotation"]) != 0) == 1, "Rotation recorded on the moved order");

        await viewer.Render(0, 100);
        Require(viewer.PageText.Contains("Page 8"), "Moved page is first: " + viewer.PageText);
        viewer.Select(0, 6);
        Require(viewer.SelectedText == "MoDocs" && await viewer.HighlightSelection("green"), "Highlight selected text");
        Require(await viewer.AddNoteAt(120, 300, "ملاحظة MoDocs"), "Add a sticky note");
        var marks = await viewer.Annotations(0);
        Require(marks.Count == 2 && marks.Any(m => m.StartsWith("highlight", StringComparison.Ordinal)) &&
            marks.Any(m => m == "note:ملاحظة MoDocs"), "Annotations on page 1: " + String.Join("|", marks));

        await viewer.Step(true);
        Require((await viewer.Annotations(0)).Count == 1, "Undo removes the note");
        await viewer.Step(false);
        Require((await viewer.Annotations(0)).Count == 2, "Redo restores the note");

        string copy = Path.Combine(evidence, "pdf-edited.pdf");
        if (File.Exists(copy)) File.Delete(copy);
        Require(await viewer.SavePdf("saveAs", copy) && File.Exists(copy) && !viewer.Dirty && !tab.Dirty, "Save edited PDF copy");
        Require(File.ReadAllBytes(source).SequenceEqual(original), "Opened original PDF unchanged");
        Require(await viewer.Edit(new { cmd = "rotate", pages = new[] { 0 }, delta = -90 }, 0) && viewer.Dirty, "Edit after save");
        Require(await viewer.SavePdf("save") && !viewer.Dirty, "Save updates the published copy");
        Require(Directory.GetFiles(evidence, "pdf-edited.previous-*.pdf").Length == 1, "Previous published version retained");
        string extracted = Path.Combine(evidence, "pdf-extract.pdf");
        if (File.Exists(extracted)) File.Delete(extracted);
        Require(await viewer.Export(new { cmd = "extract", pages = new[] { 0, 1 }, path_out = extracted }) && File.Exists(extracted), "Extract two pages");

        Require(await viewer.Edit(new { cmd = "delete", pages = new[] { 6 } }, 0) && viewer.Dirty, "Unsaved edit before close");
        // The PDF prompt opens before CloseDocument's first await, so start
        // the close from the message loop and answer the modal from here.
        Task<bool> closing = null;
        shell.BeginInvoke((Action)delegate { closing = shell.CloseDocument(tab); });
        await Wait(() => Application.OpenForms["SavePdfBeforeClosing"] != null, "PDF close asks about unsaved edits");
        ((Button)Application.OpenForms["SavePdfBeforeClosing"].Controls.Find("cancel", true).Single()).PerformClick();
        await Wait(() => closing != null && closing.IsCompleted, "Cancelled PDF close returns");
        Require(!closing.Result && shell.Current == tab && viewer.Dirty, "Cancel keeps the edited PDF open");
        closing = null;
        shell.BeginInvoke((Action)delegate { closing = shell.CloseDocument(tab); });
        await Wait(() => Application.OpenForms["SavePdfBeforeClosing"] != null, "PDF close asks again");
        ((Button)Application.OpenForms["SavePdfBeforeClosing"].Controls.Find("discard", true).Single()).PerformClick();
        await Wait(() => closing != null && closing.IsCompleted, "Discarded PDF close returns");
        Require(closing.Result, "Discard closes the PDF");

        Require(await shell.OpenDocument(copy), "Reopen saved PDF " + shell.LastError);
        var reopened = shell.Current.PdfView;
        Require(reopened.PageCount == 7 && (await reopened.Annotations(0)).Count == 2 && reopened.PageText.Contains("Page 8"),
            "Saved PDF keeps order, deletion and annotations");
        layout = await reopened.DescribePages();
        Require(Convert.ToInt32(layout[0]["rotation"]) == 270 && Convert.ToInt32(layout[2]["rotation"]) == 90, "Saved rotations");
        Capture(shell, evidence, "pdf-edited");
        Require(await shell.CloseDocument(shell.Current), "Close reopened PDF");
        Console.WriteLine("PASS PDF organize, highlight, note, undo/redo, save copy and protected update");
    }

    static async Task AnswerPassword(string password) {
        await Wait(() => Application.OpenForms["PdfPassword"] != null, "PDF password prompt");
        var box = Application.OpenForms["PdfPassword"];
        if (password == null) ((Button)box.Controls.Find("cancel", true).Single()).PerformClick();
        else {
            ((TextBox)box.Controls.Find("answer", true).Single()).Text = password;
            ((Button)box.Controls.Find("confirm", true).Single()).PerformClick();
        }
        await Wait(() => Application.OpenForms["PdfPassword"] != box, "PDF password prompt closed");
    }

    static string Fresh(string evidence, string name) {
        string target = Path.Combine(evidence, name);
        if (File.Exists(target)) File.Delete(target);
        return target;
    }

    // R12: protection with an Arabic password, watermark, Arabic page numbers,
    // three kinds of true redaction, handwritten image, form filling, digital
    // signing with a Windows certificate and offline verification. The Linux
    // inspect-r12-pdf job re-checks the outputs with qpdf and Poppler.
    // A one-page PDF whose document information names an author.
    static byte[] MinimalPdf(string author) {
        var objects = new[] { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>", "<< /Author (" + author + ") /Title (Draft) >>" };
        var pdf = new System.Text.StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Length; i++) { offsets.Add(pdf.Length); pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n"); }
        int xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append(offset.ToString("D10")).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R /Info 4 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return System.Text.Encoding.ASCII.GetBytes(pdf.ToString());
    }

    // R13 Mo Batch: a copy rename with Arabic numerals, an in-place organize
    // that is undone byte for byte, and a duplicate search that deletes nothing.
    static async Task CheckBatch(Shell shell, string evidence, string fixtures) {
        string root = Path.Combine(evidence, "batch-photos"), output = Path.Combine(evidence, "batch-copies");
        Directory.CreateDirectory(root);
        var originals = new Dictionary<string, byte[]>();
        for (int i = 1; i <= 12; i++) originals["IMG_" + (100 + i) + ".jpg"] = System.Text.Encoding.UTF8.GetBytes("photo " + i + new string('x', i * 37));
        originals["نسخة من IMG_101.jpg"] = originals["IMG_101.jpg"];
        originals["تقرير.pdf"] = System.Text.Encoding.UTF8.GetBytes("%PDF-1.4 report");
        originals["ملاحظات.docx"] = System.Text.Encoding.UTF8.GetBytes("PK notes");
        int minute = 0;
        foreach (var pair in originals) {
            string file = Path.Combine(root, pair.Key);
            File.WriteAllBytes(file, pair.Value);
            File.SetLastWriteTime(file, new DateTime(2025, 3, 1, 9, 0, 0).AddMinutes(minute++));
        }
        Func<bool> untouched = () => Directory.GetDirectories(root).Length == 0 && Directory.GetFiles(root).Length == originals.Count &&
            originals.All(pair => File.Exists(Path.Combine(root, pair.Key)) && File.ReadAllBytes(Path.Combine(root, pair.Key)).SequenceEqual(pair.Value));

        var home = Children(shell).OfType<Button>().Single(b => b.Name == "moBatch");
        Require(home.Visible, "Mo Batch is on Home");
        shell.BeginInvoke((Action)home.PerformClick);
        await Wait(() => Application.OpenForms["MoBatch"] != null, "Open Mo Batch from Home");
        var box = Application.OpenForms["MoBatch"];
        Func<string, Control> named = name => box.Controls.Find(name, true).Single();
        var summary = (Label)named("batchSummary");
        var preview = (ListView)named("batchPreview");
        Button plan = (Button)named("batchPlan"), run = (Button)named("batchRun"), undo = (Button)named("batchUndo");
        Func<string, bool, string> text = (label, arabic) => WorkspaceText.Get(label, arabic);
        Func<string, bool> says = label => summary.Text.StartsWith(text(label, false)) || summary.Text.StartsWith(text(label, true));
        Require(!run.Enabled && named("batchSource").AccessibilityObject.Name.Length > 0, "Nothing runs before a preview");
        Func<Task> waitIdle = () => Wait(() => plan.Enabled && !named("batchProgress").Visible, "Batch finished: " + summary.Text, 60000);
        Func<string, Task> confirm = async prompt => {
            await Wait(() => Application.OpenForms[prompt] != null, "Prompt " + prompt);
            ((Button)Application.OpenForms[prompt].Controls.Find("confirm", true).Single()).PerformClick();
            await Wait(() => Application.OpenForms[prompt] == null, "Close " + prompt);
        };

        named("batchSource").Text = root;
        named("batchInclude").Text = "*.jpg";
        named("batchTemplate").Text = "رحلة-{n}";
        ((ComboBox)named("batchDigits")).SelectedIndex = 1;
        named("batchDestination").Text = Path.Combine(root, "inside");
        plan.PerformClick();
        await Wait(() => says("The destination cannot be inside the source folder."), "Refuse a destination inside the source: " + summary.Text);
        Require(!run.Enabled && untouched(), "Refused plan changes nothing");

        named("batchDestination").Text = output;
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview the copy rename: " + summary.Text);
        Require(preview.VirtualListSize == 13 && Path.GetFileName(preview.Items[0].SubItems[1].Text) == "رحلة-٠٠١.jpg" &&
            Path.GetFileName(preview.Items[12].SubItems[1].Text) == "رحلة-٠١٣.jpg", "Preview lists Arabic-numbered names");
        Capture(shell, evidence, "batch-preview");
        named("batchTemplate").Text = "رحلة-{n}-";
        Require(!run.Enabled && preview.VirtualListSize == 0, "Changing an option discards the preview");
        named("batchTemplate").Text = "رحلة-{n}";
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview again");
        run.PerformClick();
        await Wait(() => !plan.Enabled || says("Finished: {0} files done, {1} failed."), "Copy run started");
        await waitIdle();
        Require(summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", false), 13, 0) ||
            summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", true), 13, 0), "Copy rename result: " + summary.Text);
        var copies = Directory.GetFiles(output).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Require(copies.Length == 13 && copies[0] == "رحلة-٠٠١.jpg" && copies[12] == "رحلة-٠١٣.jpg" &&
            !copies.Any(n => n.Contains(".mo-batch-")), "Copies carry Arabic numbers: " + String.Join(", ", copies));
        Require(File.ReadAllBytes(Path.Combine(output, "رحلة-٠٠١.jpg")).SequenceEqual(originals["IMG_101.jpg"]) &&
            File.GetLastWriteTime(Path.Combine(output, "رحلة-٠٠١.jpg")) == File.GetLastWriteTime(Path.Combine(root, "IMG_101.jpg")),
            "Copies keep content and date");
        Require(untouched(), "Copy mode leaves the originals as they were");

        ((ComboBox)named("batchOperation")).SelectedIndex = 1;
        named("batchInclude").Text = "";
        ((RadioButton)named("batchInPlace")).Checked = true;
        Require(!named("batchDestination").Enabled && !named("batchTemplate").Visible && named("batchBy").Visible, "Organize options");
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview in-place organize: " + summary.Text);
        Require(preview.VirtualListSize == originals.Count, "Organize lists every file");
        shell.BeginInvoke((Action)run.PerformClick);
        await confirm("BatchConfirm");
        await waitIdle();
        var folders = Directory.GetDirectories(root).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Require(Directory.GetFiles(root).Length == 0 && folders.Length == 3 &&
            Directory.GetFiles(Path.Combine(root, folders.Single(f => f == "Images" || f == "صور"))).Length == 13,
            "Organized into type folders: " + String.Join(", ", folders) + " | " + summary.Text);
        Capture(shell, evidence, "batch-organized");
        shell.BeginInvoke((Action)undo.PerformClick);
        await confirm("BatchUndo");
        await Wait(() => untouched(), "Undo restores every name and byte: " + summary.Text, 30000);

        ((ComboBox)named("batchOperation")).SelectedIndex = 2;
        plan.PerformClick();
        await Wait(() => !plan.Enabled || preview.VirtualListSize > 0, "Duplicate search started");
        await waitIdle();
        Require(preview.VirtualListSize == 2 && Enumerable.Range(0, 2).All(i => preview.Items[i].SubItems[0].Text.Contains("IMG_101.jpg")),
            "One group of identical photos: " + summary.Text);
        Require(untouched(), "Duplicate search deletes nothing");
        Capture(shell, evidence, "batch-duplicates");

        // Image copies: resized, turned upright, watermarked, metadata dropped.
        string pictures = Path.Combine(evidence, "batch-pictures"), web = Path.Combine(evidence, "batch-web");
        Directory.CreateDirectory(pictures);
        using (var photo = new Bitmap(400, 200, PixelFormat.Format24bppRgb)) {
            using (var g = Graphics.FromImage(photo)) { g.Clear(Color.SteelBlue); g.FillRectangle(Brushes.Orange, 0, 0, 40, 200); }
            Func<int, short, byte[], PropertyItem> tag = (id, type, value) => {
                var item = (PropertyItem)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(PropertyItem));
                item.Id = id; item.Type = type; item.Len = value.Length; item.Value = value;
                return item;
            };
            photo.SetPropertyItem(tag(0x0112, 3, new byte[] { 6, 0 }));
            photo.SetPropertyItem(tag(0x010E, 2, System.Text.Encoding.ASCII.GetBytes("private caption\0")));
            photo.Save(Path.Combine(pictures, "photo.jpg"), ImageFormat.Jpeg);
        }
        using (var logo = new Bitmap(300, 300, PixelFormat.Format32bppArgb)) logo.Save(Path.Combine(pictures, "logo.png"), ImageFormat.Png);
        File.WriteAllText(Path.Combine(pictures, "notes.txt"), "not an image");
        using (var check = Image.FromFile(Path.Combine(pictures, "photo.jpg")))
            Require(check.PropertyIdList.Contains(0x0112) && check.PropertyIdList.Contains(0x010E), "Test photo carries orientation and a caption");
        ((ComboBox)named("batchOperation")).SelectedIndex = 3;
        Require(((RadioButton)named("batchCopy")).Checked && !named("batchInPlace").Enabled && named("batchWatermark").Visible, "Image copies only");
        named("batchSource").Text = pictures;
        named("batchDestination").Text = web;
        named("batchTemplate").Text = "{name}-web";
        ((NumericUpDown)named("batchMaxWidth")).Value = 100;
        ((NumericUpDown)named("batchMaxHeight")).Value = 100;
        named("batchWatermark").Text = "مسودة";
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview image copies: " + summary.Text);
        Require(preview.VirtualListSize == 2 && summary.Text.Contains("1"), "Two images planned, the text file left out: " + summary.Text);
        run.PerformClick();
        await Wait(() => !plan.Enabled || File.Exists(Path.Combine(web, "photo-web.jpg")), "Image run started");
        await waitIdle();
        Require(summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", false), 2, 0) ||
            summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", true), 2, 0), "Image result: " + summary.Text);
        using (var copy = new Bitmap(Path.Combine(web, "photo-web.jpg"))) {
            Require(copy.Width == 50 && copy.Height == 100, "Photo turned upright and fitted: " + copy.Size);
            Require(!copy.PropertyIdList.Contains(0x0112) && !copy.PropertyIdList.Contains(0x010E), "Copy has no orientation or caption");
            var top = copy.GetPixel(25, 3);
            Require(top.R > 200 && top.G > 100 && top.B < 120, "The orange edge is now on top: " + top);
        }
        using (var copy = new Bitmap(Path.Combine(web, "logo-web.png"))) {
            Require(copy.Width == 100 && copy.Height == 100 && copy.GetPixel(2, 2).A == 0, "PNG keeps transparency");
            bool stamped = false;
            for (int y = 60; y < 100 && !stamped; y++) for (int x = 0; x < 100; x++) if (copy.GetPixel(x, y).A > 0) { stamped = true; break; }
            Require(stamped, "Watermark drawn near the bottom");
        }
        Require(Directory.GetFiles(web).Length == 2 && File.ReadAllText(Path.Combine(pictures, "notes.txt")) == "not an image" &&
            new FileInfo(Path.Combine(pictures, "photo.jpg")).Length > 0, "Only finished copies published; originals kept");
        Capture(shell, evidence, "batch-images");

        // Office files to PDF through the export service, one at a time.
        string office = Path.Combine(evidence, "batch-office"), pdfs = Path.Combine(evidence, "batch-pdf");
        Directory.CreateDirectory(office);
        foreach (string name in new[] { "writer.docx", "calc.xlsx", "impress.pptx" })
            File.Copy(Path.Combine(fixtures, name), Path.Combine(office, "تقرير " + name), true);
        File.WriteAllText(Path.Combine(office, "readme.txt"), "left alone");
        var officeBytes = Directory.GetFiles(office).ToDictionary(f => f, File.ReadAllBytes);
        ((ComboBox)named("batchOperation")).SelectedIndex = 4;
        Require(((RadioButton)named("batchCopy")).Checked && !named("batchInPlace").Enabled && !named("batchWatermark").Visible, "PDF copies only");
        named("batchSource").Text = office;
        named("batchDestination").Text = pdfs;
        named("batchTemplate").Text = "{name}";
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview PDF copies: " + summary.Text);
        Require(preview.VirtualListSize == 3, "Three Office files planned: " + summary.Text);
        run.PerformClick();
        await Wait(() => !plan.Enabled || Directory.Exists(pdfs), "PDF run started");
        await Wait(() => plan.Enabled && !named("batchProgress").Visible, "PDF run finished: " + summary.Text, 240000);
        var made = Directory.Exists(pdfs) ? Directory.GetFiles(pdfs).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray() : new string[0];
        Require(made.SequenceEqual(new[] { "تقرير calc.pdf", "تقرير impress.pdf", "تقرير writer.pdf" }) &&
            made.All(n => { var head = new byte[5]; using (var f = File.OpenRead(Path.Combine(pdfs, n))) f.Read(head, 0, 5);
                return System.Text.Encoding.ASCII.GetString(head) == "%PDF-"; }), "Three PDFs published: " + String.Join(", ", made) + " | " + summary.Text);
        Require(officeBytes.All(pair => File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)) &&
            Directory.GetFileSystemEntries(pdfs).Length == 3, "Office originals unchanged, no staging left behind");
        Capture(shell, evidence, "batch-office");

        // Cleaned PDF copies: metadata removed, damaged files fail alone.
        string papers = Path.Combine(evidence, "batch-papers"), cleaned = Path.Combine(evidence, "batch-cleaned");
        Directory.CreateDirectory(papers);
        File.WriteAllBytes(Path.Combine(papers, "signed off.pdf"), MinimalPdf("Private Person"));
        File.WriteAllText(Path.Combine(papers, "broken.pdf"), "not really a PDF");
        ((ComboBox)named("batchOperation")).SelectedIndex = 5;
        Require(((CheckBox)named("batchPdfMetadata")).Checked && named("batchPdfCompress").Visible && !named("batchInPlace").Enabled, "PDF cleaning options");
        named("batchSource").Text = papers;
        named("batchDestination").Text = cleaned;
        ((ComboBox)named("batchErrors")).SelectedIndex = 1;
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview cleaned PDFs: " + summary.Text);
        run.PerformClick();
        await Wait(() => !plan.Enabled || Directory.Exists(cleaned), "Cleaning started");
        await waitIdle();
        Require(summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", false), 1, 1) ||
            summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", true), 1, 1), "Cleaning result: " + summary.Text);
        byte[] clean = File.ReadAllBytes(Path.Combine(cleaned, "signed off.pdf"));
        Require(System.Text.Encoding.ASCII.GetString(clean, 0, 5) == "%PDF-" &&
            System.Text.Encoding.ASCII.GetString(clean).IndexOf("Private Person", StringComparison.Ordinal) < 0 &&
            System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(papers, "signed off.pdf"))).Contains("Private Person") &&
            Directory.GetFiles(cleaned).Length == 1, "Author removed from the copy only");

        // Text copies of PDFs: Arabic in reading order; a page without text is reported.
        string readings = Path.Combine(evidence, "batch-readings"), texts = Path.Combine(evidence, "batch-texts");
        Directory.CreateDirectory(readings);
        string bilingual = Path.GetFullPath(Path.Combine(fixtures, "..", "pdf", "bilingual.pdf"));
        File.Copy(bilingual, Path.Combine(readings, "مرحبا.pdf"));
        File.WriteAllBytes(Path.Combine(readings, "scan.pdf"), MinimalPdf("Scanner"));
        ((ComboBox)named("batchOperation")).SelectedIndex = 6;
        Require(named("batchPageMarks").Visible && !named("batchPdfMetadata").Visible && !named("batchInPlace").Enabled, "Text extraction options");
        ((CheckBox)named("batchPageMarks")).Checked = true;
        named("batchSource").Text = readings;
        named("batchDestination").Text = texts;
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview text copies: " + summary.Text);
        Require(preview.VirtualListSize == 2, "Two PDFs planned: " + summary.Text);
        run.PerformClick();
        await Wait(() => !plan.Enabled || Directory.Exists(texts), "Extraction started");
        await waitIdle();
        Require(summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", false), 1, 1) ||
            summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", true), 1, 1), "Extraction result: " + summary.Text);
        Require(Directory.GetFiles(texts).Select(Path.GetFileName).SequenceEqual(new[] { "مرحبا.txt" }), "Only the PDF with text became a text file");
        byte[] extracted = File.ReadAllBytes(Path.Combine(texts, "مرحبا.txt"));
        Require(extracted.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }) &&
            System.Text.Encoding.UTF8.GetString(extracted, 3, extracted.Length - 3) == "--- 1 ---\r\nMoDocs PDF\r\nمرحبا بالعالم\r\n",
            "Logical bilingual text with a page mark: " + System.Text.Encoding.UTF8.GetString(extracted));
        Require(File.ReadAllBytes(Path.Combine(readings, "مرحبا.pdf")).SequenceEqual(File.ReadAllBytes(bilingual)), "PDF original unchanged");

        // R14 OCR with the bundled engine: scans and photos become searchable PDFs,
        // then their text is read back and compared with what was printed.
        string ocrFixtures = Path.GetFullPath(Path.Combine(fixtures, "..", "ocr"));
        string scans = Path.Combine(evidence, "batch-scans"), searchable = Path.Combine(evidence, "batch-searchable"),
            recognized = Path.Combine(evidence, "batch-recognized");
        Directory.CreateDirectory(scans);
        var scanNames = new[] { "scan.pdf", "scan-rotated.pdf", "clean.png", "degraded.png" };
        foreach (var name in scanNames) File.Copy(Path.Combine(ocrFixtures, name), Path.Combine(scans, name));
        var scanOriginals = scanNames.ToDictionary(n => n, n => File.ReadAllBytes(Path.Combine(scans, n)));
        ((ComboBox)named("batchOperation")).SelectedIndex = 7;
        Require(named("batchOcrLanguages").Visible && named("batchOcrForce").Visible && !named("batchPageMarks").Visible &&
            !named("batchInPlace").Enabled, "OCR options");
        named("batchSource").Text = scans;
        named("batchDestination").Text = searchable;
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview OCR: " + summary.Text);
        Require(preview.VirtualListSize == 4, "Four scans planned: " + summary.Text);
        var ocrClock = Stopwatch.StartNew();
        run.PerformClick();
        await Wait(() => !plan.Enabled || Directory.Exists(searchable), "OCR started");
        await waitIdle();
        ocrClock.Stop();
        if (summary.Text != String.Format(text("Finished: {0} files done, {1} failed.", false), 4, 0) &&
            summary.Text != String.Format(text("Finished: {0} files done, {1} failed.", true), 4, 0)) {
            // Diagnostics: each file's reason, and the bundled engine run directly.
            for (int i = 0; i < preview.VirtualListSize; i++)
                Console.WriteLine("OCR item: " + String.Join(" | ", preview.Items[i].SubItems.Cast<ListViewItem.ListViewSubItem>().Select(x => x.Text)));
            string engine = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime", "ocr", "tesseract.exe");
            Console.WriteLine("OCR engine present: " + File.Exists(engine) + " " + engine);
            if (File.Exists(engine)) {
                var info = new ProcessStartInfo(engine, "\"" + Path.Combine(ocrFixtures, "clean.png") + "\" stdout -l ara+eng --psm 3 --tessdata-dir \"" +
                    Path.Combine(Path.GetDirectoryName(engine), "tessdata") + "\"") {
                    UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
                using (var direct = Process.Start(info)) {
                    string printed = direct.StandardOutput.ReadToEnd(), error = direct.StandardError.ReadToEnd();
                    direct.WaitForExit(120000);
                    Console.WriteLine("OCR engine direct run: exit " + direct.ExitCode + " stderr " + error + " stdout " + printed);
                }
            }
        }
        Require(summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", false), 4, 0) ||
            summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", true), 4, 0), "OCR result: " + summary.Text);
        Require(new HashSet<string>(Directory.GetFiles(searchable).Select(Path.GetFileName)).SetEquals(
            new[] { "scan.pdf", "scan-rotated.pdf", "clean.pdf", "degraded.pdf" }), "Searchable copies");
        foreach (var name in scanNames)
            Require(File.ReadAllBytes(Path.Combine(scans, name)).SequenceEqual(scanOriginals[name]), "Scan original unchanged: " + name);

        ((ComboBox)named("batchOperation")).SelectedIndex = 6;
        ((CheckBox)named("batchPageMarks")).Checked = false;
        named("batchSource").Text = searchable;
        named("batchDestination").Text = recognized;
        plan.PerformClick();
        await Wait(() => run.Enabled, "Preview recognized text: " + summary.Text);
        run.PerformClick();
        await Wait(() => !plan.Enabled || Directory.Exists(recognized), "Reading recognized text");
        await waitIdle();
        Require(summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", false), 4, 0) ||
            summary.Text == String.Format(text("Finished: {0} files done, {1} failed.", true), 4, 0), "Recognized text result: " + summary.Text);
        var truth = OcrLines(File.ReadAllText(Path.Combine(ocrFixtures, "truth.txt"), System.Text.Encoding.UTF8));
        var rates = new Dictionary<string, double>();
        foreach (var name in new[] { "scan", "scan-rotated", "clean", "degraded" }) {
            var found = OcrLines(File.ReadAllText(Path.Combine(recognized, name + ".txt"), System.Text.Encoding.UTF8));
            int errors = truth.Sum(line => found.Select(other => EditDistance(line, other)).Concat(new[] { line.Length }).Min());
            rates[name] = Math.Round((double)errors / truth.Sum(line => line.Length), 3);
            // Which line costs the errors, for the record (ocr-lines.txt is UTF-8).
            foreach (var line in truth) {
                var closest = found.OrderBy(other => EditDistance(line, other)).FirstOrDefault() ?? "";
                if (EditDistance(line, closest) > 3)
                    File.AppendAllText(Path.Combine(evidence, "ocr-lines.txt"), name + "\texpected\t" + line + "\n" + name + "\tread\t" + closest + "\n",
                        System.Text.Encoding.UTF8);
            }
        }
        if (File.Exists(Path.Combine(evidence, "ocr-lines.txt")))
            Console.WriteLine("OCR lines with errors (UTF-8 escaped): " + String.Concat(File.ReadAllText(Path.Combine(evidence, "ocr-lines.txt"),
                System.Text.Encoding.UTF8).Select(c => c < 128 ? c.ToString() : "\\u" + ((int)c).ToString("x4"))));
        File.WriteAllText(Path.Combine(evidence, "ocr-metrics.json"), "{" + String.Join(", ",
            rates.Select(r => String.Format(System.Globalization.CultureInfo.InvariantCulture, "\"{0}\": {{\"cer\": {1}}}", r.Key, r.Value))) +
            String.Format(System.Globalization.CultureInfo.InvariantCulture, ", \"seconds\": {0:F1}, \"files\": 4", ocrClock.Elapsed.TotalSeconds) + "}");
        Console.WriteLine("OCR metrics " + File.ReadAllText(Path.Combine(evidence, "ocr-metrics.json")));
        Require(rates["scan"] < 0.25 && rates["scan-rotated"] < 0.25 && rates["clean"] < 0.25 && rates["degraded"] < 0.45,
            "OCR accuracy within limits: " + String.Join(", ", rates.Select(r => r.Key + "=" + r.Value)));
        ((Button)named("cancel")).PerformClick();
        await Wait(() => Application.OpenForms["MoBatch"] == null, "Close Mo Batch");
        Console.WriteLine("PASS Mo Batch: Arabic-numbered copies, in-place organize undone byte for byte, duplicates found, image copies converted, Office files to PDF, PDFs cleaned, text extracted in reading order, scans made searchable and read back");
    }

    // Types a full path into the system open or save dialog the shell just opened.
    static async Task FillFileDialog(string path, string stage) {
        IntPtr dialog = IntPtr.Zero;
        await Wait(() => {
            dialog = GetForegroundWindow();
            var name = new System.Text.StringBuilder(64);
            uint owner;
            GetWindowThreadProcessId(dialog, out owner);
            GetClassName(dialog, name, name.Capacity);
            return owner == (uint)Process.GetCurrentProcess().Id && name.ToString() == "#32770";
        }, stage, 15000);
        await Task.Delay(400);
        Clipboard.SetText(path);
        SendKeys.SendWait("%n");
        SendKeys.SendWait("^a");
        SendKeys.SendWait("^v");
        await Task.Delay(150);
        SendKeys.SendWait("{ENTER}");
    }

    static void Mouse(Control control, string name, MouseEventArgs args) {
        typeof(Control).GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Invoke(control, new object[] { args });
    }

    // R14 Mo Scan: a skewed phone-style photo with a shadow and a clean page are
    // added through the real file picker, straightened, cleaned up, cropped,
    // reordered and saved as one searchable PDF; the originals stay unchanged.
    static async Task CheckScan(Shell shell, string evidence, string fixtures) {
        string ocrFixtures = Path.GetFullPath(Path.Combine(fixtures, "..", "ocr"));
        string input = Path.Combine(evidence, "scan-input"), output = Path.Combine(evidence, "scan-output");
        Directory.CreateDirectory(input);
        Directory.CreateDirectory(output);
        string photo = Path.Combine(input, "صورة الصفحة.jpg"), plain = Path.Combine(input, "page two.png");
        using (var clean = new Bitmap(Path.Combine(ocrFixtures, "clean.png")))
        using (var shot = new Bitmap(clean.Width + 200, clean.Height + 240, PixelFormat.Format24bppRgb)) {
            using (var g = Graphics.FromImage(shot)) {
                g.Clear(Color.White);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.TranslateTransform(shot.Width / 2f, shot.Height / 2f);
                g.RotateTransform(4);
                g.TranslateTransform(-clean.Width / 2f, -clean.Height / 2f);
                g.DrawImage(clean, 0, 0, clean.Width, clean.Height);
                g.ResetTransform();
                using (var shade = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, shot.Width, shot.Height),
                    Color.FromArgb(120, 30, 30, 30), Color.FromArgb(0, 30, 30, 30), 0f))
                    g.FillRectangle(shade, 0, 0, shot.Width, shot.Height);
            }
            shot.SetResolution(300, 300);
            shot.Save(photo, ImageFormat.Jpeg);
        }
        File.Copy(Path.Combine(ocrFixtures, "clean.png"), plain);
        var originals = new[] { photo, plain }.ToDictionary(f => f, File.ReadAllBytes);

        var home = Children(shell).OfType<Button>().Single(b => b.Name == "moScan");
        Require(home.Visible, "Mo Scan is on Home");
        shell.BeginInvoke((Action)home.PerformClick);
        await Wait(() => Application.OpenForms["MoScan"] != null, "Open Mo Scan from Home");
        var box = Application.OpenForms["MoScan"];
        Func<string, Control> named = name => box.Controls.Find(name, true).Single();
        var list = (ListBox)named("scanPages");
        var preview = (PictureBox)named("scanPreview");
        var status = named("scanStatus");
        Func<string, Button> button = name => (Button)named(name);
        Require(!button("scanSave").Enabled && !button("scanStraighten").Enabled, "Nothing to save before pages are added");
        int count = 0;
        foreach (var path in new[] { photo, plain }) {
            count++;
            shell.BeginInvoke((Action)button("scanAdd").PerformClick);
            await FillFileDialog(path, "Image picker for " + Path.GetFileName(path));
            int expected = count;
            await Wait(() => list.Items.Count == expected && button("scanAdd").Enabled, "Page added: " + status.Text, 30000);
        }
        Require(list.Items[0].ToString().Contains("صورة الصفحة.jpg") && list.Items[1].ToString().Contains("page two.png"), "Pages listed in order");

        list.SelectedIndex = 0;
        double skewBefore = ScanImaging.Skew((Bitmap)preview.Image);
        Require(Math.Abs(skewBefore - 4) < 0.6, "The 4° skew is measured: " + skewBefore);
        string shown = status.Text;
        button("scanStraighten").PerformClick();
        await Wait(() => button("scanStraighten").Enabled && status.Text != shown && status.Text.Contains("°"), "Straighten: " + status.Text, 30000);
        double skewAfter = ScanImaging.Skew((Bitmap)preview.Image);
        Require(Math.Abs(skewAfter) < 0.5, "Straightened: " + skewAfter);

        ((ComboBox)named("scanMode")).SelectedIndex = 2;
        using (var look = new Bitmap(preview.Image)) {
            bool binary = true;
            for (int y = 0; y < look.Height; y += 37)
                for (int x = 0; x < look.Width; x += 37) {
                    var c = look.GetPixel(x, y);
                    if (!(c.R == c.G && c.G == c.B && (c.R < 16 || c.R > 239))) binary = false;
                }
            Require(binary, "Document look is black and white");
            int light = 0, samples = 0;
            for (int y = look.Height / 10; y < look.Height; y += look.Height / 10, samples++)
                if (look.GetPixel(12, y).R > 239) light++;
            Require(light >= samples - 1, "The shadow on the left edge became white paper: " + light + "/" + samples);
        }

        var full = preview.Image.Size;
        float scale = Math.Min((float)preview.ClientSize.Width / full.Width, (float)preview.ClientSize.Height / full.Height);
        float left = (preview.ClientSize.Width - full.Width * scale) / 2, top = (preview.ClientSize.Height - full.Height * scale) / 2;
        Func<double, double, Point> at = (fx, fy) => new Point((int)(left + fx * full.Width * scale), (int)(top + fy * full.Height * scale));
        Require(!button("scanCrop").Enabled, "Crop waits for a selection");
        var from = at(0.03, 0.04); var to = at(0.97, 0.96);
        Mouse(preview, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, from.X, from.Y, 0));
        Mouse(preview, "OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, to.X, to.Y, 0));
        Mouse(preview, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, to.X, to.Y, 0));
        Require(button("scanCrop").Enabled, "Selection enables crop");
        button("scanCrop").PerformClick();
        await Wait(() => button("scanCrop").Enabled == false && button("scanTurnLeft").Enabled && preview.Image.Width < full.Width, "Crop applied", 30000);
        var cropped = preview.Image.Size;
        Require(Math.Abs(cropped.Width - full.Width * 0.94) < full.Width * 0.02 && Math.Abs(cropped.Height - full.Height * 0.92) < full.Height * 0.02,
            "Cropped to the selection: " + cropped);
        button("scanTurnRight").PerformClick();
        await Wait(() => button("scanTurnRight").Enabled && preview.Image.Width == cropped.Height, "Rotate right", 30000);
        button("scanTurnLeft").PerformClick();
        await Wait(() => button("scanTurnLeft").Enabled && preview.Image.Size == cropped, "Rotate left back", 30000);

        list.SelectedIndex = 1;
        button("scanUp").PerformClick();
        Require(list.Items[0].ToString().Contains("page two.png") && list.SelectedIndex == 0, "Page moved up");
        button("scanDown").PerformClick();
        Require(list.Items[0].ToString().Contains("صورة الصفحة.jpg") && list.SelectedIndex == 1, "Page moved back down");

        // No scanner is attached to the test machine: the person is told so and nothing changes.
        shown = status.Text;
        shell.BeginInvoke((Action)button("scanAcquire").PerformClick);
        try {
            await Wait(() => button("scanAcquire").Enabled && status.Text != shown, "Scanner without a device", 20000);
        } catch {
            Capture(shell, evidence, "scan-device-dialog");
            SendKeys.SendWait("{ESC}");
            throw;
        }
        Require(status.Text == "No scanner or camera was found. Connect one and install its driver, or add image files." ||
            status.Text == "لم يُعثر على ماسح ضوئي أو كاميرا. وصّل جهازًا وثبّت برنامج تشغيله، أو أضف ملفات صور.", "No scanner reported: " + status.Text);
        Require(list.Items.Count == 2, "Pages unchanged without a scanner");

        Require(((CheckBox)named("scanSearchable")).Checked && named("scanLanguages").Enabled, "Searchable PDF is the default");
        string result = Path.Combine(output, "مسح ضوئي.pdf");
        var clock = Stopwatch.StartNew();
        shell.BeginInvoke((Action)button("scanSave").PerformClick);
        await FillFileDialog(result, "Save dialog for the scan");
        await Wait(() => File.Exists(result) && button("scanSave").Enabled, "Scan saved: " + status.Text, 240000);
        clock.Stop();
        Require(System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(result), 0, 5) == "%PDF-", "Scan is a PDF");
        Require(Directory.GetFiles(output).Select(Path.GetFileName).SequenceEqual(new[] { "مسح ضوئي.pdf" }), "No temporary files left beside the scan");
        foreach (var pair in originals) Require(File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value), "Image original unchanged: " + pair.Key);
        Capture(shell, evidence, "scan-saved");
        button("cancel").PerformClick();
        await Wait(() => Application.OpenForms["MoScan"] == null, "Close Mo Scan after saving without a prompt");

        Require(await shell.OpenDocument(result), "Open the saved scan " + shell.LastError);
        var text = Children(shell.Current.PdfView).OfType<RichTextBox>().Single().Text;
        var truth = OcrLines(File.ReadAllText(Path.Combine(ocrFixtures, "truth.txt"), System.Text.Encoding.UTF8));
        var found = OcrLines(text);
        int errors = truth.Sum(line => found.Select(other => EditDistance(line, other)).Concat(new[] { line.Length }).Min());
        double cer = Math.Round((double)errors / truth.Sum(line => line.Length), 3);
        File.WriteAllText(Path.Combine(evidence, "scan-metrics.json"), String.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{{\"skew_measured\": {0}, \"skew_after\": {1}, \"page1_cer\": {2}, \"save_seconds\": {3:F1}, \"pages\": 2}}",
            skewBefore, skewAfter, cer, clock.Elapsed.TotalSeconds));
        Console.WriteLine("Scan metrics " + File.ReadAllText(Path.Combine(evidence, "scan-metrics.json")));
        Require(cer < 0.35, "Straightened, shadowed photo reads back: CER " + cer + " text: " + text);
        Require(await shell.CloseDocument(shell.Current), "Close the saved scan");
        Console.WriteLine("PASS Mo Scan: picker import, 4° skew straightened, shadow removed, crop, rotate, reorder, no-scanner message, searchable PDF read back");
    }

    // A folder picker (SHBrowseForFolder) has no text box: select the folder
    // with BFFM_SETSELECTIONW, the message the dialog itself handles, then OK.
    static async Task FillFolderDialog(string path, string stage) {
        IntPtr dialog = IntPtr.Zero;
        await Wait(() => {
            dialog = GetForegroundWindow();
            var name = new System.Text.StringBuilder(64);
            uint owner;
            GetWindowThreadProcessId(dialog, out owner);
            GetClassName(dialog, name, name.Capacity);
            return owner == (uint)Process.GetCurrentProcess().Id && name.ToString() == "#32770";
        }, stage, 15000);
        await Task.Delay(400);
        SendMessage(dialog, 0x400 + 103, (IntPtr)1, path);
        await Task.Delay(300);
        PostMessage(GetDlgItem(dialog, 1), 0xF5, IntPtr.Zero, IntPtr.Zero);
    }

    // R15 Mo Archive: a ZIP protected with AES is made through the real pickers,
    // grows by one file, renames and removes an entry, opens an entry view-only
    // in a tab, refuses a wrong password, tests and extracts; a RAR5 archive is
    // browsed read-only and extracted; a hostile ZIP writes only its safe files.
    static readonly List<string> softFailures = new List<string>();
    static string Esc(string value) {
        return String.Concat((value ?? "<null>").Select(c => c < 32 || c > 126 ? "\\u" + ((int)c).ToString("x4") : c.ToString()));
    }
    // CheckText reports every failure at once: one CI cycle is expensive.
    static void Soft(bool condition, string reason) {
        if (!condition) { softFailures.Add(reason); Console.WriteLine("SOFT FAIL " + reason); }
    }

    static async Task CheckText(Shell shell, string evidence) {
        softFailures.Clear();
        string work = Path.Combine(evidence, "text-work");
        Directory.CreateDirectory(work);
        var utf8 = new System.Text.UTF8Encoding(false);

        // Arabic UTF-8 opens right to left with lines and wrap.
        string arabic = Path.Combine(work, "ملاحظات.txt");
        File.WriteAllText(arabic, "السطر الأول\r\nالسطر الثاني\r\nthird line\r\n", utf8);
        Soft(await shell.OpenDocument(arabic), "Open Arabic text " + shell.LastError);
        var tab = shell.Current;
        var view = tab.TextView;
        Soft(view != null && view.EncodingKey == "utf-8" && view.Editor.RightToLeft == RightToLeft.Yes && view.Editor.WordWrap,
            "Arabic text opens as UTF-8, right to left, wrapped");
        Soft(view.Editor.Text == "السطر الأول\nالسطر الثاني\nthird line\n" && view.Editor.Lines.Length >= 3,
            "Text normalized for editing: " + Esc(view.Editor.Text) + " lines=" + view.Editor.Lines.Length);
        Soft(!tab.Dirty && !view.Dirty, "Opening a file does not mark it edited: tab=" + tab.Dirty + " view=" + view.Dirty + " revision=" + view.Revision + " modified=" + view.Editor.Modified + " trace=" + TextView.TraceText());
        view.GoTo(3);
        Soft(view.Editor.GetLineFromCharIndex(view.Editor.SelectionStart) == 2, "Go to line");

        // Undo returns typing only: recoloring stays out of the history.
        view.Editor.Select(view.Editor.TextLength, 0);
        view.Editor.SelectedText = "إضافة";
        Soft(tab.Dirty, "Typing marks the tab edited: revision=" + view.Revision + " len=" + view.Editor.TextLength);
        await Task.Delay(900);
        view.Editor.Undo();
        Soft(view.Editor.Text == "السطر الأول\nالسطر الثاني\nthird line\n", "One undo removes the typed text: " + Esc(view.Editor.Text));

        // Find and replace.
        view.FindBox.Text = "السطر";
        Soft(view.Find(false) && view.Editor.SelectedText == "السطر", "Find Arabic word");
        view.ReplaceBox.Text = "سطر";
        Soft(view.ReplaceAll() == 2 && view.Editor.Text.StartsWith("سطر الأول", StringComparison.Ordinal), "Replace all: " + Esc(view.Editor.Text));

        // Recovery snapshot keeps every character, encrypted for this user.
        await shell.CheckpointEdits();
        string recovery = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoDocs", "Recovery", tab.RecoveryId + ".txt.recovery");
        Soft(File.Exists(recovery), "Text recovery snapshot written");
        string restored = System.Text.Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(recovery), null, DataProtectionScope.CurrentUser));
        Soft(restored.Contains("سطر الثاني") && restored.Contains("\r\n"), "Recovery holds the latest text and line endings: " + Esc(restored));

        // Saving the original is never in place: Save asks for a new name.
        string saved = Path.Combine(work, "ملاحظات-محفوظة.txt");
        Soft(await shell.SaveDocument(tab, saved) && !tab.Dirty, "Save edited text as a new file");
        Soft(File.ReadAllText(arabic, utf8).StartsWith("السطر الأول", StringComparison.Ordinal), "Original text untouched");
        Soft(File.ReadAllBytes(saved).SequenceEqual(utf8.GetBytes(view.Editor.Text.Replace("\n", "\r\n"))), "Saved bytes keep UTF-8 and CRLF: " + Esc(utf8.GetString(File.ReadAllBytes(saved))) + " vs " + Esc(view.Editor.Text));
        Soft(await shell.CloseDocument(tab), "Close saved text");
        Soft(!File.Exists(recovery), "Recovery cleared after a clean close");

        // Windows-1256 is detected and kept on save.
        var legacy = System.Text.Encoding.GetEncoding(1256);
        string old = Path.Combine(work, "قديم.txt");
        File.WriteAllBytes(old, legacy.GetBytes("مرحبا بالعالم العربي\nسطر ثان\n"));
        Soft(await shell.OpenDocument(old), "Open Windows-1256 text");
        tab = shell.Current; view = tab.TextView;
        Soft(view.EncodingKey == "windows-1256" && view.Editor.Text.StartsWith("مرحبا", StringComparison.Ordinal) && view.Newline == "\n",
            "Arabic Windows code page and LF detected: " + view.EncodingKey + " " + Esc(view.Editor.Text) + " nl=" + Esc(view.Newline));
        view.Editor.Select(view.Editor.TextLength, 0);
        view.Editor.SelectedText = "خاتمة";
        string legacyCopy = Path.Combine(work, "قديم-نسخة.txt");
        Soft(await shell.SaveDocument(tab, legacyCopy), "Save Windows-1256 text");
        Soft(legacy.GetString(File.ReadAllBytes(legacyCopy)) == "مرحبا بالعالم العربي\nسطر ثان\nخاتمة", "Encoding and line endings kept: " + Esc(legacy.GetString(File.ReadAllBytes(legacyCopy))));
        view.Editor.SelectedText = " 😀";
        Soft(!await shell.SaveDocument(tab, legacyCopy, "update") && shell.LastError == "TextEncodingLoss",
            "Characters the encoding cannot hold are refused, not replaced");
        tab.TextView.Editor.Undo();
        Soft(await shell.SaveDocument(tab, legacyCopy, "update"), "Update after removing the unsupported character");
        Soft(await shell.CloseDocument(tab), "Close Windows-1256 text");

        // JSON: colors, structure check and formatting.
        string json = Path.Combine(work, "data.json");
        File.WriteAllText(json, "{\"name\":\"مو\",\"count\":3,\"ok\":true}", utf8);
        Soft(await shell.OpenDocument(json), "Open JSON");
        tab = shell.Current; view = tab.TextView;
        Soft(view.Format == "JSON" && view.LiveColors, "JSON view with live colors");
        Soft(view.ColorAt(2) == view.ExpectedColor(TextFiles.Kind.Key) && view.ColorAt(9) == view.ExpectedColor(TextFiles.Kind.String) &&
            view.ColorAt(21) == view.ExpectedColor(TextFiles.Kind.Number), "JSON keys, strings and numbers colored: " + view.ColorAt(2) + " " + view.ColorAt(9) + " " + view.ColorAt(21));
        Soft(view.CheckStructure(false) == null && view.FormatDocument() && view.Editor.Lines.Length == 5, "JSON checked and formatted: " + view.Editor.Lines.Length);
        view.Editor.Undo();
        Soft(view.Editor.Text == "{\"name\":\"مو\",\"count\":3,\"ok\":true}", "Formatting undoes in one step: " + Esc(view.Editor.Text));
        view.Editor.Select(view.Editor.TextLength, 0);
        view.Editor.SelectedText = ",";
        Soft(view.CheckStructure(false) != null && !view.FormatDocument(), "Malformed JSON reported, not formatted");
        await Task.Delay(900);
        Soft(view.ColorAt(2) == view.ExpectedColor(TextFiles.Kind.Key), "Colors survive editing");
        view.Editor.Undo();
        Soft(view.CheckStructure(false) == null, "Undo restores valid JSON");
        Soft(await shell.SaveDocument(tab, Path.Combine(work, "data-copy.json")) && await shell.CloseDocument(tab), "Save and close JSON");

        // XML with a DTD is refused by the checker; binary data never opens as text.
        string xml = Path.Combine(work, "entity.xml");
        File.WriteAllText(xml, "<?xml version=\"1.0\"?><!DOCTYPE a [<!ENTITY x \"y\">]><a>&x;</a>", utf8);
        Soft(await shell.OpenDocument(xml), "Open XML");
        Soft(shell.Current.TextView.CheckStructure(false) != null, "DTD processing prohibited");
        Soft(await shell.CloseDocument(shell.Current), "Close XML");
        string binary = Path.Combine(work, "binary.txt");
        File.WriteAllBytes(binary, new byte[] { 0x4D, 0x5A, 0x00, 0x00, 0x03, 0x00, 0xFF, 0xFF, 0x00, 0x00 });
        Soft(!await shell.OpenDocument(binary) && shell.LastError == "BinaryText", "Binary data refused");
        if (softFailures.Count > 0) lock (TextView.Trace) foreach (string line in TextView.Trace) Console.WriteLine("TRACE " + line);
        if (softFailures.Count > 0) throw new InvalidOperationException("Mo Text: " + String.Join(" | ", softFailures));
        Console.WriteLine("PASS Mo Text encodings, editing, colors, find, structure, recovery and saving");
    }

    // BMP, GIF, TIFF and ICO open for viewing only; several pages or frames are refused, never cut to the first.
    static async Task CheckImageFormats(Shell shell, string evidence) {
        softFailures.Clear();
        string work = Path.Combine(evidence, "image-formats");
        Directory.CreateDirectory(work);
        Func<int, Bitmap> make = delegate(int side) {
            var picture = new Bitmap(side, side, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var paint = Graphics.FromImage(picture)) paint.Clear(Color.FromArgb(255, 230, 120, 20));
            return picture;
        };
        Func<Color, bool> orange = delegate(Color c) { return Math.Abs(c.R - 230) <= 40 && Math.Abs(c.G - 120) <= 40 && Math.Abs(c.B - 20) <= 40; };
        Func<string, int, Task> viewed = async delegate(string file, int side) {
            string name = Path.GetFileName(file);
            Soft(await shell.OpenDocument(file), "Open " + name + " " + shell.LastError);
            var tab = shell.Current;
            if (tab == null || tab.ImageView == null) { Soft(false, name + " opens in the image viewer"); return; }
            using (var shown = tab.ImageView.CloneImage())
                Soft(shown.Width == side && shown.Height == side && orange(shown.GetPixel(side / 2, side / 2)),
                    name + " shows " + shown.Width + "x" + shown.Height + " " + shown.GetPixel(side / 2, side / 2));
            Soft(tab.ReadOnly && !tab.Dirty, name + " is view-only: readOnly=" + tab.ReadOnly + " dirty=" + tab.Dirty);
            Soft(await shell.CloseDocument(tab), "Close " + name);
        };
        var formats = new[] { Tuple.Create("صورة.bmp", System.Drawing.Imaging.ImageFormat.Bmp),
            Tuple.Create("صورة.gif", System.Drawing.Imaging.ImageFormat.Gif), Tuple.Create("صورة.tif", System.Drawing.Imaging.ImageFormat.Tiff) };
        foreach (var format in formats) {
            string file = Path.Combine(work, format.Item1);
            using (var picture = make(48)) picture.Save(file, format.Item2);
            await viewed(file, 48);
        }
        // An icon holds the same picture in several sizes: the largest is shown.
        Func<int, byte[]> png = delegate(int side) {
            using (var picture = make(side)) using (var memory = new MemoryStream()) { picture.Save(memory, System.Drawing.Imaging.ImageFormat.Png); return memory.ToArray(); }
        };
        byte[] small = png(16), large = png(64);
        using (var icon = new MemoryStream()) {
            var write = new BinaryWriter(icon);
            write.Write((ushort)0); write.Write((ushort)1); write.Write((ushort)2);
            write.Write((byte)16); write.Write((byte)16); write.Write((byte)0); write.Write((byte)0); write.Write((ushort)1); write.Write((ushort)32);
            write.Write(small.Length); write.Write(6 + 32);
            write.Write((byte)64); write.Write((byte)64); write.Write((byte)0); write.Write((byte)0); write.Write((ushort)1); write.Write((ushort)32);
            write.Write(large.Length); write.Write(6 + 32 + small.Length);
            write.Write(small); write.Write(large); write.Flush();
            File.WriteAllBytes(Path.Combine(work, "أيقونة.ico"), icon.ToArray());
        }
        await viewed(Path.Combine(work, "أيقونة.ico"), 64);

        // Two TIFF pages: refused with its own reason, and the file stays as it was.
        string pages = Path.Combine(work, "صفحتان.tif");
        var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/tiff");
        using (var first = make(32)) using (var second = make(32)) {
            var parameters = new System.Drawing.Imaging.EncoderParameters(1);
            parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)System.Drawing.Imaging.EncoderValue.MultiFrame);
            first.Save(pages, codec, parameters);
            parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)System.Drawing.Imaging.EncoderValue.FrameDimensionPage);
            first.SaveAdd(second, parameters);
            parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)System.Drawing.Imaging.EncoderValue.Flush);
            first.SaveAdd(parameters);
        }
        byte[] pagesBefore = File.ReadAllBytes(pages);
        Soft(!await shell.OpenDocument(pages) && shell.LastError == "MultiFrameImage", "Two-page TIFF refused: " + shell.LastError);
        Soft(File.ReadAllBytes(pages).SequenceEqual(pagesBefore), "Refused TIFF unchanged");
        // Two GIF frames: the same rule.
        byte[] frame = { 0x21, 0xF9, 0x04, 0x00, 0x0A, 0x00, 0x00, 0x00, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0x02, 0x02, 0x44, 0x01, 0x00 };
        var animated = new List<byte>(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 1, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF });
        animated.AddRange(frame); animated.AddRange(frame); animated.Add(0x3B);
        string moving = Path.Combine(work, "متحركة.gif");
        File.WriteAllBytes(moving, animated.ToArray());
        Soft(!await shell.OpenDocument(moving) && shell.LastError == "MultiFrameImage", "Animated GIF refused: " + shell.LastError);
        // A text file renamed to an image is refused, not shown blank.
        string fake = Path.Combine(work, "ليست صورة.bmp");
        File.WriteAllText(fake, "plain text", new System.Text.UTF8Encoding(false));
        Soft(!await shell.OpenDocument(fake), "A text file named .bmp is refused");
        if (softFailures.Count > 0) throw new InvalidOperationException("Image formats: " + String.Join(" | ", softFailures));
        Console.WriteLine("PASS Image viewer: BMP, GIF, TIFF and ICO open view-only; two-page TIFF and animated GIF refused; originals untouched");
    }

    // What a scanner hands over, replayed from files: WIA's own ImageFile object loads each file the way a
    // device returns it, then the real transfer code turns it into pages. No scanner is needed.
    static void CheckScanTransfer(string evidence) {
        softFailures.Clear();
        string work = Path.Combine(evidence, "scan-transfer");
        Directory.CreateDirectory(work);
        Type wia = Type.GetTypeFromProgID("WIA.ImageFile");
        Console.WriteLine("WIA ImageFile available: " + (wia != null));
        Func<string, List<string>> receive = delegate(string native) {
            string folder = Path.Combine(work, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            object image = null;
            try {
                if (wia == null) return ScanImaging.ToPngPages(native, folder);
                image = Activator.CreateInstance(wia);
                wia.InvokeMember("LoadFile", System.Reflection.BindingFlags.InvokeMethod, null, image, new object[] { native });
                var pages = Shell.SaveAcquired(image, folder);
                Soft(Directory.GetFiles(folder).Length == pages.Count, "Only the pages stay in the scan folder: " + Directory.GetFiles(folder).Length + " files for " + pages.Count + " pages");
                return pages;
            } finally { if (image != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(image); }
        };
        // A4 at 600 dpi as BMP: 35 megapixels, over the 24-megapixel limit of the ordinary loader.
        string big = Path.Combine(work, "a4-600.bmp");
        using (var sheet = new Bitmap(4960, 7016, System.Drawing.Imaging.PixelFormat.Format24bppRgb)) {
            sheet.SetResolution(600, 600);
            using (var paint = Graphics.FromImage(sheet)) { paint.Clear(Color.White); paint.FillRectangle(Brushes.Black, 400, 400, 2000, 300); }
            sheet.Save(big, System.Drawing.Imaging.ImageFormat.Bmp);
        }
        var bigPages = receive(big);
        Soft(bigPages.Count == 1, "A4 BMP gives one page: " + bigPages.Count);
        if (bigPages.Count == 1) {
            var page = ScanImaging.Load(bigPages[0]);
            Soft(Math.Max(page.Image.Width, page.Image.Height) <= ScanImaging.MaxSide && page.Image.Height > page.Image.Width,
                "A4 page is bounded and portrait: " + page.Image.Size);
            Soft(page.Dpi > 340 && page.Dpi < 380, "Physical size kept (about 359 dpi): " + page.Dpi);
            // The black bar spans x 400-2400 and y 400-700 of the 4960 x 7016 original: probe its centre.
            float reduced = page.Image.Width / 4960f;
            Color bar = page.Image.GetPixel((int)(1400 * reduced), (int)(550 * reduced));
            Color paper = page.Image.GetPixel(page.Image.Width / 2, page.Image.Height * 3 / 4);
            Soft(bar.R < 40 && paper.R > 220, "Content survives the reduction: bar " + bar + ", paper " + paper);
            page.Image.Dispose(); page.Original.Dispose();
        }
        // A document feeder: one TIFF, two pages.
        string feeder = Path.Combine(work, "feeder.tif");
        var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/tiff");
        using (var first = new Bitmap(600, 800)) using (var second = new Bitmap(600, 800)) {
            using (var paint = Graphics.FromImage(first)) paint.Clear(Color.White);
            using (var paint = Graphics.FromImage(second)) paint.Clear(Color.LightGray);
            var parameters = new System.Drawing.Imaging.EncoderParameters(1);
            parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)System.Drawing.Imaging.EncoderValue.MultiFrame);
            first.Save(feeder, codec, parameters);
            parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)System.Drawing.Imaging.EncoderValue.FrameDimensionPage);
            first.SaveAdd(second, parameters);
            parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.SaveFlag, (long)System.Drawing.Imaging.EncoderValue.Flush);
            first.SaveAdd(parameters);
        }
        var feederPages = receive(feeder);
        Soft(feederPages.Count == 2, "Two-page TIFF gives two pages: " + feederPages.Count);
        if (feederPages.Count == 2) {
            using (var one = new Bitmap(feederPages[0])) using (var two = new Bitmap(feederPages[1]))
                Soft(one.GetPixel(300, 400).R > 240 && two.GetPixel(300, 400).R < 230 && two.GetPixel(300, 400).R > 180, "Pages stay in order and keep their content");
        }
        // JPEG, the usual answer of a camera or a compact scanner.
        string photo = Path.Combine(work, "photo.jpg");
        using (var picture = new Bitmap(640, 480)) {
            using (var paint = Graphics.FromImage(picture)) paint.Clear(Color.FromArgb(255, 230, 120, 20));
            picture.Save(photo, System.Drawing.Imaging.ImageFormat.Jpeg);
        }
        var photoPages = receive(photo);
        Soft(photoPages.Count == 1 && ScanImaging.Load(photoPages[0]).Image.Width == 640, "JPEG gives one page of the same size");
        // Something that is not an image is refused with a reason, and leaves nothing behind.
        string junk = Path.Combine(work, "junk.bmp");
        File.WriteAllText(junk, "not a picture");
        string junkFolder = Path.Combine(work, "junk-pages");
        Directory.CreateDirectory(junkFolder);
        string reason = null;
        try { ScanImaging.ToPngPages(junk, junkFolder); } catch (IOException ex) { reason = ex.Message; }
        Soft(reason == "UnreadableImage" && Directory.GetFiles(junkFolder).Length == 0, "Unreadable data refused cleanly: " + reason);
        if (softFailures.Count > 0) throw new InvalidOperationException("Scan transfer: " + String.Join(" | ", softFailures));
        Console.WriteLine("PASS Scanner transfer: BMP at 600 dpi, two-page TIFF and JPEG become bounded PNG pages with their physical size; unreadable data refused");
    }

    static async Task CheckArchive(Shell shell, string evidence, string fixtures) {
        bool ar = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar";
        Func<string, string> say = english => WorkspaceText.Get(english, ar);
        string archives = Path.GetFullPath(Path.Combine(fixtures, "..", "archive"));
        string work = Path.Combine(evidence, "archive-work");
        Directory.CreateDirectory(work);
        string report = Path.Combine(work, "تقرير.txt"), table = Path.Combine(work, "notes.csv");
        File.WriteAllText(report, "تقرير المبيعات\r\nSales report\r\n", System.Text.Encoding.UTF8);
        File.WriteAllText(table, "item,count\r\nقلم,3\r\n", System.Text.Encoding.UTF8);
        string target = Path.Combine(work, "أرشيف.zip");

        var home = Children(shell).OfType<Button>().Single(b => b.Name == "moArchive");
        Require(home.Visible, "Mo Archive is on Home");
        shell.BeginInvoke((Action)home.PerformClick);
        await Wait(() => Application.OpenForms["MoArchive"] != null, "Open Mo Archive from Home");
        var box = Application.OpenForms["MoArchive"];
        Func<string, Control> named = name => box.Controls.Find(name, true).Single();
        Func<string, Button> button = name => (Button)named(name);
        var list = (ListView)named("archiveEntries");
        var status = named("archiveStatus");
        var password = (TextBox)named("archivePassword");
        Func<bool> idle = () => button("archiveOpen").Enabled;
        Func<string, int> row = name => list.Items.Cast<ListViewItem>().ToList().FindIndex(i => i.Text == name);
        Action<string> select = name => {
            list.SelectedIndices.Clear();
            int index = row(name);
            Require(index >= 0, "Entry listed: " + name);
            list.Items[index].Selected = true;
            list.Focus();
        };
        Require(!button("archiveAdd").Enabled && !button("archiveExtractAll").Enabled, "Nothing to change before an archive is open");

        password.Text = "سر";
        shell.BeginInvoke((Action)button("archiveNew").PerformClick);
        await FillFileDialog(report, "Pick the file for the new archive");
        await FillFileDialog(target, "Name the new archive");
        await Wait(() => idle() && list.Items.Count == 1, "Archive made: " + status.Text, 60000);
        Require(File.Exists(target), "The archive is on disk");
        byte[] raw = File.ReadAllBytes(target);
        bool aes = false;
        for (int i = 0; i + 3 < raw.Length; i++)
            if (raw[i] == 0x01 && raw[i + 1] == 0x99 && raw[i + 2] == 0x07 && raw[i + 3] == 0x00) { aes = true; break; }
        Require(aes, "The ZIP entry carries the WinZip AES field");
        Require(list.Items[0].SubItems[3].Text == say("File, protected"), "The entry shows as protected");

        shell.BeginInvoke((Action)button("archiveAdd").PerformClick);
        await FillFileDialog(table, "Add a file");
        await Wait(() => idle() && list.Items.Count == 2, "File added: " + status.Text, 60000);

        select("notes.csv");
        shell.BeginInvoke((Action)button("archiveRename").PerformClick);
        await Wait(() => Application.OpenForms["archiveName"] != null, "Rename asks for a name");
        var ask = Application.OpenForms["archiveName"];
        ask.Controls.Find("archiveNewName", true).Single().Text = "data.csv";
        ((Button)ask.Controls.Find("ok", true).Single()).PerformClick();
        await Wait(() => idle() && row("data.csv") >= 0 && row("notes.csv") < 0, "Renamed: " + status.Text, 60000);

        select("تقرير.txt");
        var host = Children(shell).OfType<DocumentHost>().Single();
        int tabs = host.Pages.Count;
        button("archiveOpenEntry").PerformClick();
        await Wait(() => idle() && host.Pages.Count == tabs + 1 && !shell.Current.Busy, "Entry opened in a tab: " + status.Text, 60000);
        var opened = shell.Current;
        Require(opened.ReadOnly, "An entry from an archive opens view-only");
        Require(opened.FilePath.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase) && !opened.FilePath.StartsWith(work),
            "The tab shows a private copy, not the archive: " + opened.FilePath);
        Require(await shell.CloseDocument(opened), "Close the archive entry");
        box.Activate();

        select("data.csv");
        shell.BeginInvoke((Action)button("archiveRemove").PerformClick);
        await Wait(() => Application.OpenForms["archiveRemoveConfirm"] != null, "Remove asks first");
        ((Button)Application.OpenForms["archiveRemoveConfirm"].Controls.Find("confirm", true).Single()).PerformClick();
        await Wait(() => idle() && list.Items.Count == 1 && row("تقرير.txt") == 0, "Removed: " + status.Text, 60000);

        password.Text = "خطأ";
        button("archiveTest").PerformClick();
        await Wait(() => idle() && status.Text == say("The password is not correct."), "Wrong password refused: " + status.Text, 60000);
        password.Text = "سر";
        button("archiveTest").PerformClick();
        string intact = say("The archive is intact: {0} files, {1} checked.");
        await Wait(() => idle() && status.Text.StartsWith(intact.Substring(0, intact.IndexOf('{'))), "Test passes: " + status.Text, 60000);

        string outFolder = Path.Combine(work, "out");
        Directory.CreateDirectory(outFolder);
        shell.BeginInvoke((Action)button("archiveExtractAll").PerformClick);
        await FillFolderDialog(outFolder, "Extract all into a folder");
        string extracted = Path.Combine(outFolder, "أرشيف", "تقرير.txt");
        await Wait(() => idle() && File.Exists(extracted), "Extracted: " + status.Text, 60000);
        Require(File.ReadAllBytes(extracted).SequenceEqual(File.ReadAllBytes(report)), "The extracted file matches the original byte for byte");

        password.Text = "";
        shell.BeginInvoke((Action)button("archiveOpen").PerformClick);
        await FillFileDialog(Path.Combine(archives, "rar5-unicode.rar"), "Open a RAR5 archive");
        await Wait(() => idle() && list.Items.Count > 0 && box.Text.Contains("rar5-unicode.rar"), "RAR listed: " + status.Text, 60000);
        Require(!button("archiveAdd").Enabled && !button("archiveRemove").Enabled, "RAR is read-only");
        string rarOut = Path.Combine(work, "rar-out");
        Directory.CreateDirectory(rarOut);
        shell.BeginInvoke((Action)button("archiveExtractAll").PerformClick);
        await FillFolderDialog(rarOut, "Extract the RAR");
        await Wait(() => idle() && Directory.Exists(Path.Combine(rarOut, "rar5-unicode")) &&
            Directory.EnumerateFiles(Path.Combine(rarOut, "rar5-unicode"), "*", SearchOption.AllDirectories).Any(), "RAR extracted: " + status.Text, 60000);
        var rarFiles = Directory.EnumerateFiles(Path.Combine(rarOut, "rar5-unicode"), "*", SearchOption.AllDirectories).ToList();
        Console.WriteLine("RAR5 extracted: " + String.Join(" | ", rarFiles.Select(f => f.Substring(rarOut.Length + 1))
            .Select(f => String.Concat(f.Select(c => c < 128 ? c.ToString() : "\\u" + ((int)c).ToString("x4"))))));

        shell.BeginInvoke((Action)button("archiveOpen").PerformClick);
        await FillFileDialog(Path.Combine(archives, "hostile-names.zip"), "Open the hostile ZIP");
        await Wait(() => idle() && list.Items.Count == 7, "Hostile ZIP listed: " + status.Text, 60000);
        int red = list.Items.Cast<ListViewItem>().Count(i => i.ForeColor == Color.Firebrick);
        Require(red == 4, "Four unsafe names are marked: " + red);
        string hostileOut = Path.Combine(work, "hostile-out");
        Directory.CreateDirectory(hostileOut);
        shell.BeginInvoke((Action)button("archiveExtractAll").PerformClick);
        await FillFolderDialog(hostileOut, "Extract the hostile ZIP");
        string landed = Path.Combine(hostileOut, "hostile-names");
        await Wait(() => idle() && File.Exists(Path.Combine(landed, "ok.txt")), "Hostile ZIP extracted: " + status.Text, 60000);
        var written = Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories)
            .Where(f => f.StartsWith(hostileOut, StringComparison.OrdinalIgnoreCase)).Select(f => f.Substring(landed.Length + 1)).OrderBy(f => f).ToList();
        Require(written.SequenceEqual(new[] { "folder\\Same.txt", "ok.txt" }), "Only safe entries were written: " + String.Join(", ", written));
        Require(!File.Exists(Path.Combine(hostileOut, "escape.txt")) && !File.Exists(Path.Combine(Path.GetPathRoot(work), "rooted.txt")),
            "Nothing escaped the destination");
        Require(status.Text.Contains("5"), "Five skipped entries are reported: " + status.Text);

        ((Button)named("cancel")).PerformClick();
        await Wait(() => Application.OpenForms["MoArchive"] == null, "Close Mo Archive");
        Console.WriteLine("PASS Mo Archive: AES ZIP made through the pickers, add, rename, remove, view-only entry tab, wrong password, test, extract, RAR5 read-only extract, hostile names refused");
    }

    static List<string> OcrLines(string value) {
        value = System.Text.RegularExpressions.Regex.Replace(value, "[\u200E\u200F\u202A-\u202E\uFEFF]", "");
        return value.Split('\n').Select(l => String.Join(" ", l.Split(new[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries)))
            .Where(l => l.Length > 0).ToList();
    }

    static int EditDistance(string a, string b) {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++) {
            int previous = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++) {
                int kept = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1));
                previous = kept;
            }
        }
        return row[b.Length];
    }

    // R13 Mo Automation: the rule-based assistant builds steps from an Arabic
    // request and refuses an unsupported one; the builder adds and reorders a
    // step and limits another with a rule; the recipe is saved, checked and
    // run through staging folders, and only the finished copies are published.
    static async Task CheckAutomation(Shell shell, string evidence) {
        string root = Path.Combine(evidence, "automation-source"), output = Path.Combine(evidence, "automation-result");
        Directory.CreateDirectory(root);
        for (int i = 1; i <= 2; i++)
            using (var photo = new Bitmap(300, 150, PixelFormat.Format24bppRgb)) {
                using (var g = Graphics.FromImage(photo)) g.Clear(i == 1 ? Color.SteelBlue : Color.SeaGreen);
                photo.Save(Path.Combine(root, "photo" + i + ".jpg"), ImageFormat.Jpeg);
            }
        File.WriteAllBytes(Path.Combine(root, "report.pdf"), MinimalPdf("Private Person"));
        File.WriteAllText(Path.Combine(root, "notes.txt"), "passes through");
        var originals = Directory.GetFiles(root).ToDictionary(f => f, File.ReadAllBytes);

        var home = Children(shell).OfType<Button>().Single(b => b.Name == "moAutomation");
        Require(home.Visible, "Mo Automation is on Home");
        shell.BeginInvoke((Action)home.PerformClick);
        await Wait(() => Application.OpenForms["MoAutomation"] != null, "Open Mo Automation from Home");
        var box = Application.OpenForms["MoAutomation"];
        Func<string, Control> named = name => box.Controls.Find(name, true).Single();
        var summary = (Label)named("autoSummary");
        var answer = (Label)named("autoAnswer");
        var list = (ListBox)named("autoSteps");
        Button build = (Button)named("autoBuild"), run = (Button)named("autoRun");
        Func<string, bool, string> text = (label, arabic) => WorkspaceText.Get(label, arabic);
        Require(!run.Enabled && list.Items.Count == 0 && named("autoAsk").AccessibilityObject.Name.Length > 0, "Nothing to run before steps exist");

        named("autoAsk").Text = "ابعت الملفات بالإيميل";
        build.PerformClick();
        await Wait(() => answer.Text.Contains("ابعت"), "Unsupported request refused: " + answer.Text);
        Require(list.Items.Count == 0, "A refused request adds no step");
        named("autoAsk").Text = "صغّر الصور";
        build.PerformClick();
        await Wait(() => answer.Text == text("Resize to what size? For example: resize images to 1280.", false) ||
            answer.Text == text("Resize to what size? For example: resize images to 1280.", true), "Ambiguous request asks: " + answer.Text);
        Require(list.Items.Count == 0, "A question adds no step");
        named("autoAsk").Text = "صغّر الصور إلى ٦٠ بكسل ثم رقّم من 01 بالأرقام العربية";
        build.PerformClick();
        await Wait(() => list.Items.Count == 2, "Assistant builds two steps: " + answer.Text);
        list.SelectedIndex = 0;
        await Wait(() => box.Controls.Find("autoParam_max_width", true).Length == 1, "Image step editor");
        Require(((NumericUpDown)named("autoParam_max_width")).Value == 60 && ((NumericUpDown)named("autoParam_max_height")).Value == 60,
            "Resize parsed from Arabic digits");
        list.SelectedIndex = 1;
        await Wait(() => box.Controls.Find("autoParam_digits", true).Length == 1, "Rename step editor");
        Require(((ComboBox)named("autoParam_digits")).SelectedIndex == 1 && ((NumericUpDown)named("autoParam_pad")).Value == 2,
            "Arabic numerals with two digits");
        ((ComboBox)named("autoWhenType")).SelectedIndex = 1;
        Require(list.Items[1].ToString().Contains(text("images", false)) || list.Items[1].ToString().Contains(text("images", true)),
            "The rule shows in the step: " + list.Items[1]);
        ((ComboBox)named("autoAddOp")).SelectedIndex = 4;
        ((Button)named("autoAdd")).PerformClick();
        await Wait(() => list.Items.Count == 3 && list.SelectedIndex == 2, "Builder adds the PDF step");
        Require(((CheckBox)named("autoParam_metadata")).Checked, "PDF step removes metadata by default");
        ((Button)named("autoUp")).PerformClick();
        Require(list.SelectedIndex == 1 && list.Items[1].ToString().StartsWith("2. ") && !list.Items[1].ToString().Contains("{n}") && list.Items[2].ToString().Contains("{n}") &&
            list.Items[2].ToString().StartsWith("3. "), "Step moved up: " + String.Join(" | ", list.Items.Cast<object>()));

        named("autoSource").Text = root;
        named("autoDestination").Text = output;
        ((Button)named("autoCheck")).PerformClick();
        await Wait(() => summary.Text == text("Every step has files to work on.", false) || summary.Text == text("Every step has files to work on.", true),
            "Check finds files for every step: " + summary.Text);
        string recipeName = "وصفة الاختبار " + Guid.NewGuid().ToString("N").Substring(0, 6);
        named("autoName").Text = recipeName;
        ((CheckBox)named("autoFavorite")).Checked = true;
        ((Button)named("autoSave")).PerformClick();
        var recipes = (ComboBox)named("autoRecipes");
        await Wait(() => recipes.Items.Cast<object>().Any(i => i.ToString() == "★ " + recipeName), "Recipe saved as a favorite");
        Capture(shell, evidence, "automation-recipe");

        run.PerformClick();
        await Wait(() => !run.Enabled, "Recipe run started");
        await Wait(() => run.Enabled && !named("autoProgress").Visible, "Recipe finished: " + summary.Text, 120000);
        Require(summary.Text == String.Format(text("Recipe finished: {0} files in the destination, {1} failed.", false), 4, 0) ||
            summary.Text == String.Format(text("Recipe finished: {0} files in the destination, {1} failed.", true), 4, 0), "Recipe result: " + summary.Text);
        var made = Directory.GetFiles(output).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Require(made.SequenceEqual(new[] { "notes.txt", "photo1 ٠١.jpg", "photo2 ٠٢.jpg", "report.pdf" }), "Published results: " + String.Join(", ", made));
        using (var photo = new Bitmap(Path.Combine(output, "photo1 ٠١.jpg")))
            Require(photo.Width == 60 && photo.Height == 30, "Photo resized in the chain: " + photo.Size);
        Require(File.ReadAllText(Path.Combine(output, "notes.txt")) == "passes through", "Unselected file passed through unchanged");
        Require(System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(output, "report.pdf"))).IndexOf("Private Person", StringComparison.Ordinal) < 0,
            "PDF cleaned in the chain");
        Require(originals.All(pair => File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)) && Directory.GetFiles(root).Length == 4,
            "Originals unchanged");
        Require(!Directory.GetDirectories(Shell.BatchJournal, "stage-*").Any(), "No staging folder left behind");

        ((Button)named("autoHistory")).PerformClick();
        await Wait(() => ((ListView)named("autoResults")).VirtualListSize > 0, "History lists the run: " + summary.Text);
        // Opt-in automatic runs: a weekly Windows scheduled task and watching
        // the folder while MoDocs is open, taking only files added later.
        Func<string> recipeId = () => (string)((List<Dictionary<string, object>>)recipes.Tag)
            .Single(r => (string)r["name"] == recipeName)["id"];
        ((CheckBox)named("autoWatch")).Checked = true;
        ((ComboBox)named("autoSchedule")).SelectedIndex = 2;
        ((ComboBox)named("autoDay")).SelectedIndex = 4;
        shell.BeginInvoke((Action)((Button)named("autoSave")).PerformClick);
        await Wait(() => Application.OpenForms["AutomationConsent"] != null, "Automatic runs ask first");
        ((Button)Application.OpenForms["AutomationConsent"].Controls.Find("confirm", true).Single()).PerformClick();
        await Wait(() => summary.Text.EndsWith(text("It will run automatically and take only files it has not processed before.", false)) ||
            summary.Text.EndsWith(text("It will run automatically and take only files it has not processed before.", true)), "Automatic runs on: " + summary.Text, 30000);
        string id = recipeId();
        string task = Shell.ScheduledCommand(id);
        Require(task != null && task.Contains("--run-recipe " + id) && task.Contains("Friday"), "Weekly scheduled task created: " + task);
        Require(shell.WatchCount == 1, "Folder watched while MoDocs is open");
        Require(await shell.RunUnattended(id, "schedule") == "nothing", "A scheduled run skips files already processed: " + shell.LastAutomationResult);
        File.Copy(Path.Combine(root, "photo1.jpg"), Path.Combine(root, "photo3.jpg"));
        await Wait(() => File.Exists(Path.Combine(output, "photo3 ٠١.jpg")), "Watched folder processes the new photo: " + shell.LastAutomationResult, 90000);
        await Wait(() => shell.LastAutomationResult == "done", "Watched run finished: " + shell.LastAutomationResult, 30000);
        Require(Directory.GetFiles(output).Length == 5, "Only the new file was processed: " + String.Join(", ", Directory.GetFiles(output).Select(Path.GetFileName)));
        using (var photo = new Bitmap(Path.Combine(output, "photo3 ٠١.jpg")))
            Require(photo.Width == 60 && photo.Height == 30, "Watched copy resized: " + photo.Size);
        ((CheckBox)named("autoWatch")).Checked = false;
        ((ComboBox)named("autoSchedule")).SelectedIndex = 0;
        ((Button)named("autoSave")).PerformClick();
        await Wait(() => shell.WatchCount == 0 && !Shell.HasScheduledTask(id), "Turning automatic runs off removes the task and the watch", 30000);
        File.Copy(Path.Combine(root, "photo2.jpg"), Path.Combine(root, "photo4.jpg"));
        await Task.Delay(6000);
        Require(!Directory.GetFiles(output).Any(f => f.Contains("photo4")), "No run after watching stopped");

        recipes.SelectedIndex = recipes.Items.Cast<object>().ToList().FindIndex(i => i.ToString() == "★ " + recipeName);
        shell.BeginInvoke((Action)((Button)named("autoDeleteRecipe")).PerformClick);
        await Wait(() => Application.OpenForms["AutomationDelete"] != null, "Delete prompt");
        ((Button)Application.OpenForms["AutomationDelete"].Controls.Find("confirm", true).Single()).PerformClick();
        await Wait(() => !recipes.Items.Cast<object>().Any(i => i.ToString().EndsWith(recipeName)), "Recipe deleted");
        Capture(shell, evidence, "automation-result");
        ((Button)named("cancel")).PerformClick();
        await Wait(() => Application.OpenForms["MoAutomation"] == null, "Close Mo Automation");
        Console.WriteLine("PASS Mo Automation: assistant refused and asked, built Arabic steps, builder rule and reorder, recipe saved, chain published resized, numbered and cleaned copies, weekly task and folder watch took only the new file");
    }

    // R15: the archive steps of Mo Automation on the real archive.dll.
    static async Task CheckAutomationArchive(Shell shell, string evidence) {
        string root = Path.Combine(evidence, "archive-steps-source"), output = Path.Combine(evidence, "archive-steps-result");
        Directory.CreateDirectory(root);
        var utf8 = new System.Text.UTF8Encoding(false);
        File.WriteAllText(Path.Combine(root, "ملاحظات.txt"), "مرحبا بالعالم", utf8);
        using (var zip = ZipFile.Open(Path.Combine(root, "old.zip"), ZipArchiveMode.Create)) {
            foreach (string entry in new[] { "docs/a.txt", "b.txt" })
                using (var writer = new StreamWriter(zip.CreateEntry(entry).Open(), utf8)) writer.Write("alpha " + entry);
        }
        var originals = Directory.GetFiles(root).ToDictionary(f => f, File.ReadAllBytes);

        var home = Children(shell).OfType<Button>().Single(b => b.Name == "moAutomation");
        shell.BeginInvoke((Action)home.PerformClick);
        await Wait(() => Application.OpenForms["MoAutomation"] != null, "Open Mo Automation for the archive steps");
        var box = Application.OpenForms["MoAutomation"];
        Func<string, Control> named = name => box.Controls.Find(name, true).Single();
        var summary = (Label)named("autoSummary");
        var list = (ListBox)named("autoSteps");
        var run = (Button)named("autoRun");
        ((ComboBox)named("autoAddOp")).SelectedIndex = 8;
        ((Button)named("autoAdd")).PerformClick();
        await Wait(() => list.Items.Count == 1 && box.Controls.Find("autoParam_kind", true).Length == 1, "Archive conversion step editor");
        ((ComboBox)named("autoParam_kind")).SelectedIndex = 1;
        ((ComboBox)named("autoAddOp")).SelectedIndex = 7;
        ((Button)named("autoAdd")).PerformClick();
        await Wait(() => list.Items.Count == 2 && list.SelectedIndex == 1 && box.Controls.Find("autoParam_kind", true).Length == 1, "Archive pack step editor");
        Require(((ComboBox)named("autoParam_kind")).SelectedIndex == 0 && ((NumericUpDown)named("autoParam_level")).Value == 6,
            "Pack defaults to ZIP at level 6");
        Require(list.Items[0].ToString().Contains("7Z"), "The conversion step shows its format: " + list.Items[0]);
        named("autoSource").Text = root;
        named("autoDestination").Text = output;
        run.PerformClick();
        await Wait(() => !run.Enabled, "Archive recipe started");
        await Wait(() => run.Enabled && !named("autoProgress").Visible, "Archive recipe finished: " + summary.Text, 120000);
        Require(summary.Text == String.Format(WorkspaceText.Get("Recipe finished: {0} files in the destination, {1} failed.", false), 2, 0) ||
            summary.Text == String.Format(WorkspaceText.Get("Recipe finished: {0} files in the destination, {1} failed.", true), 2, 0),
            "Archive recipe result: " + summary.Text);
        var made = Directory.GetFiles(output).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Require(made.SequenceEqual(new[] { "old.7z", "ملاحظات.txt.zip" }), "Archive results: " + String.Join(", ", made));
        byte[] seven = File.ReadAllBytes(Path.Combine(output, "old.7z"));
        Require(seven.Length > 32 && seven[0] == 0x37 && seven[1] == 0x7A && seven[2] == 0xBC && seven[3] == 0xAF && seven[4] == 0x27 && seven[5] == 0x1C,
            "The converted archive is a 7Z file");
        using (var zip = ZipFile.OpenRead(Path.Combine(output, "ملاحظات.txt.zip"))) {
            Require(zip.Entries.Count == 1 && zip.Entries[0].FullName == "ملاحظات.txt", "The packed archive keeps the Arabic name: " +
                String.Join(", ", zip.Entries.Select(e => e.FullName)));
            using (var reader = new StreamReader(zip.Entries[0].Open(), utf8)) Require(reader.ReadToEnd() == "مرحبا بالعالم", "The packed file reads back");
        }
        Require(originals.All(pair => File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)) && Directory.GetFiles(root).Length == 2,
            "Archive step originals unchanged");
        Require(!Directory.GetFileSystemEntries(output, ".*").Any() && !Directory.GetFileSystemEntries(root, ".*").Any(),
            "No private archive files are left behind");
        ((Button)named("cancel")).PerformClick();
        await Wait(() => Application.OpenForms["MoAutomation"] == null, "Close Mo Automation after the archive steps");
        Console.WriteLine("PASS Mo Automation archive steps: a ZIP converted to 7Z and a file packed into a ZIP with its Arabic name, originals untouched, no private files left");
    }

    // R13 measurement: a three-step recipe over 100 Office documents with
    // Arabic names: to PDF, compressed without metadata, then numbered.
    static async Task CheckAutomationScale(Shell shell, string evidence, string fixtures) {
        string root = Path.Combine(evidence, "scale-documents"), output = Path.Combine(evidence, "scale-pdf");
        Directory.CreateDirectory(root);
        for (int i = 1; i <= 100; i++)
            File.Copy(Path.Combine(fixtures, "writer.docx"), Path.Combine(root, "تقرير " + i.ToString("D3") + ".docx"));
        var step = (Func<string, Dictionary<string, object>, Dictionary<string, object>>)((op, values) =>
            new Dictionary<string, object> { { "op", op }, { "params", values } });
        var recipe = new Dictionary<string, object> {
            { "steps", new List<Dictionary<string, object>> {
                step("office_pdf", new Dictionary<string, object>()),
                step("pdf_clean", new Dictionary<string, object> { { "metadata", true }, { "compress", true } }),
                step("rename", new Dictionary<string, object> { { "template", "{n} - {name}" }, { "pad", 3 } }) } },
            { "on_error", "skip" }, { "collision", "stop" }, { "recursive", false }, { "include", new string[0] }, { "exclude", new string[0] } };
        var run = new AutomationRun();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await shell.RunRecipe(recipe, root, output, run);
        clock.Stop();
        var made = Directory.Exists(output) ? Directory.GetFiles(output).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray() : new string[0];
        string report = String.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{{\"documents\": 100, \"steps\": 3, \"seconds\": {0:F1}, \"per_document\": {1:F2}, \"published\": {2}, \"failed\": {3}, \"shell_peak_working_set_mb\": {4:F0}",
            clock.Elapsed.TotalSeconds, clock.Elapsed.TotalSeconds / 100, made.Length, result["failed"],
            System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0) + "}";  // a closing brace after a format spec is misread
        File.WriteAllText(Path.Combine(evidence, "automation-scale.json"), report);
        Console.WriteLine("Automation scale: " + report);
        lock (run.Rows)
            foreach (var row in run.Rows.Where(r => r[1] != "Result" && r[1] != "النتيجة"))
                Console.WriteLine("Automation scale problem: " + String.Join(" | ", row));
        Require((string)result["state"] == "done" && Convert.ToInt32(result["failed"]) == 0 && made.Length == 100,
            "100 documents through three steps: " + result["state"] + " " + result["error"] + " " + made.Length);
        Require(made[0] == "001 - تقرير 001.pdf" && made[99] == "100 - تقرير 100.pdf", "Numbered PDF names: " + made[0] + " … " + made[99]);
        Require(made.All(n => { var head = new byte[5]; using (var f = File.OpenRead(Path.Combine(output, n))) f.Read(head, 0, 5);
            return System.Text.Encoding.ASCII.GetString(head) == "%PDF-"; }), "Every result is a PDF");
        Require(Directory.GetFiles(root).Length == 100 && !Directory.GetDirectories(Shell.BatchJournal, "stage-*").Any(),
            "Originals kept and no staging left behind");
        Console.WriteLine("PASS Mo Automation measured: 100 Office documents to compressed, cleaned, numbered PDFs in " +
            clock.Elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " s");
    }

    static async Task CheckPdfAdvanced(Shell shell, string evidence, string fixtures) {
        string root = Path.GetFullPath(Path.Combine(fixtures, ".."));
        string source = Path.Combine(evidence, "pdf-advanced-source.pdf");
        File.Copy(Path.Combine(root, "windows-writer", "print-range-eight-pages.pdf"), source, true);
        byte[] original = File.ReadAllBytes(source);
        const string secret = "سر-MoDocs-2026";
        var all = Enumerable.Range(0, 8).ToList();

        Require(await shell.OpenDocument(source), "Open PDF for protection " + shell.LastError);
        var viewer = shell.Current.PdfView;
        Require(!viewer.Encrypted && viewer.Editable, "Plain PDF is editable");
        var tools = Children(viewer).OfType<ToolStrip>().Single().Items.OfType<ToolStripDropDownButton>().Single(i => i.Name == "pdfTools");
        foreach (string label in new[] { "Protect and clean…", "Watermark…", "Page numbers…", "Redact selected text", "Redact an area",
            "Redact every match…", "Mo Privacy Shield…", "Fill form…", "Handwritten signature…", "Digital signature…",
            "Verify signatures…", "Mo Smart Compare…", "Export text…" })
            Require(tools.DropDownItems.Cast<ToolStripItem>().Any(i => i.Text == label || i.Text == WorkspaceText.Get(label, true)), "PDF tool " + label);
        var privacy = await viewer.ScanPrivacy();
        Require(privacy.ContainsKey("hidden") && ((System.Collections.IEnumerable)privacy["sensitive"]).Cast<object>().Count() == 0, "Privacy scan of a clean PDF");
        viewer.SetSaveOptions(secret, null, true, true, true, true);
        string protectedCopy = Fresh(evidence, "pdf-protected.pdf");
        Require(await viewer.SavePdf("saveAs", protectedCopy) && File.Exists(protectedCopy), "Save AES-256 protected copy");
        Require(await shell.CloseDocument(shell.Current), "Close plain PDF");
        Require(File.ReadAllBytes(source).SequenceEqual(original), "Original unchanged by protection");

        var opening = shell.OpenDocument(protectedCopy);
        await AnswerPassword(null);
        Require(!await opening, "Cancelling the password closes the tab");
        opening = shell.OpenDocument(protectedCopy);
        await AnswerPassword("wrong-password");
        await AnswerPassword(secret);
        Require(await opening, "Open protected PDF after a wrong password " + shell.LastError);
        viewer = shell.Current.PdfView;
        Require(viewer.Encrypted && viewer.Editable && viewer.PageCount == 8 && (string)viewer.SaveOptions["password"] == secret,
            "Protected PDF unlocked and keeps its password for saving");

        Require(await viewer.Watermark(all, "نسخة مراجعة", 40, "#5D6D7E", 0.3, true), "Arabic watermark " + viewer.LastEditError);
        Require(await viewer.NumberPages(all, "page-n-of-ar", "arabic", "bottom-center", 1, 11), "Arabic page numbers " + viewer.LastEditError);
        await viewer.Render(0, 100);
        int at = viewer.PageText.IndexOf("MoDocs", StringComparison.Ordinal);
        Require(at >= 0, "Page 1 text before redaction: " + viewer.PageText);
        viewer.Select(at, at + 6);
        Require(await viewer.RedactSelection() && !viewer.PageText.Contains("MoDocs") && viewer.PageText.Contains("Page 1"),
            "Redact the selected word: " + viewer.PageText);
        Require(await viewer.CountMatches("Page 3") == 1 && await viewer.RedactEverywhere("Page 3"), "Redact every match " + viewer.LastEditError);
        await viewer.Render(1, 100);
        var size = viewer.RenderedSize;
        Require(await viewer.RedactBox(new Rectangle(0, 0, size.Width, size.Height)) && viewer.PageText.Trim().Length == 0,
            "Redact the whole of page 2: " + viewer.PageText);
        await viewer.Render(3, 100);
        size = viewer.RenderedSize;
        using (var ink = new Bitmap(300, 100, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(ink))
            using (var pen = new Pen(Color.Navy, 4)) {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawBezier(pen, 10, 80, 80, 0, 160, 100, 290, 20);
            }
            Require(await viewer.StampInk(ink, new Rectangle(size.Width / 2, size.Height * 3 / 4, size.Width / 3, size.Height / 10)),
                "Place a handwritten signature image " + viewer.LastEditError);
        }
        string advanced = Fresh(evidence, "pdf-advanced.pdf");
        Require(await viewer.SavePdf("saveAs", advanced), "Save protected, redacted copy");
        string exported = Fresh(evidence, "pdf-advanced.txt");
        Require(await viewer.ExportText(exported) && File.Exists(exported), "Export text");
        string words = File.ReadAllText(exported);
        int markers = (words.Length - words.Replace("MoDocs", "").Length) / 6;
        Require(!words.Contains("Page 2") && !words.Contains("Page 3") && words.Contains("Page 4") && markers == 6,
            "Exported text has no redacted words (" + markers + " markers)");
        Capture(shell, evidence, "pdf-advanced");
        Require(await shell.CloseDocument(shell.Current), "Close protected PDF");

        string form = Path.Combine(evidence, "pdf-form-source.pdf");
        File.Copy(Path.Combine(root, "windows-pdf", "form-fields.pdf"), form, true);
        Require(await shell.OpenDocument(form), "Open form " + shell.LastError);
        viewer = shell.Current.PdfView;
        var fields = await viewer.Fields();
        var name = fields.Single(f => (string)f["name"] == "name");
        var agree = fields.Single(f => (string)f["name"] == "agree");
        Require(await viewer.SetField(0, Convert.ToInt32(name["slot"]), "محمد حسين") &&
                await viewer.SetField(0, Convert.ToInt32(agree["slot"]), true), "Fill text and check box " + viewer.LastEditError);
        fields = await viewer.Fields();
        Require((string)fields.Single(f => (string)f["name"] == "name")["value"] == "محمد حسين" &&
                Convert.ToBoolean(fields.Single(f => (string)f["name"] == "agree")["checked"]), "Form values read back");
        Require(await viewer.SavePdf("saveAs", Fresh(evidence, "pdf-form.pdf")), "Save filled form");
        Require(await shell.CloseDocument(shell.Current), "Close form");

        var certificate = PdfViewer.SigningCertificates().Cast<X509Certificate2>()
            .FirstOrDefault(c => c.Subject.Contains("MoDocs Test Signer"));
        Require(certificate != null, "Test signing certificate is offered");
        Require(await shell.OpenDocument(source), "Open PDF to sign " + shell.LastError);
        viewer = shell.Current.PdfView;
        string signedCopy = Fresh(evidence, "pdf-signed.pdf");
        Require(await viewer.SignDigitally(certificate, signedCopy, "MoDocs test") && File.Exists(signedCopy), "Digitally sign a copy");
        var comparison = await viewer.CompareWith(signedCopy);
        var compared = ((System.Collections.IEnumerable)comparison["pages"]).Cast<Dictionary<string, object>>().ToList();
        Require(compared.Count == 8 && compared.All(p => (string)p["status"] == "same"), "Signing does not change page content");
        Require(await shell.CloseDocument(shell.Current), "Close signed source");
        Require(File.ReadAllBytes(source).SequenceEqual(original), "Original unchanged by signing");
        Require(await shell.OpenDocument(signedCopy), "Open signed copy " + shell.LastError);
        var checks = await shell.Current.PdfView.VerifySignatures();
        Require(checks.Count == 1 && checks[0].Supported && checks[0].Intact && checks[0].WholeFile && checks[0].Signer.Contains("MoDocs Test Signer"),
            "Signature verifies offline");
        Require(await shell.CloseDocument(shell.Current), "Close signed copy");
        File.WriteAllBytes(Path.Combine(evidence, "pdf-signer.cer"), certificate.Export(X509ContentType.Cert));
        Console.WriteLine("PASS PDF protection, watermark, numbers, redaction, handwriting, forms and digital signature");
    }

    static async Task CheckNew(Shell shell, string evidence) {
        foreach (var format in new[] { new[] {"blank",".docx"}, new[] {"sheet",".xlsx"}, new[] {"presentation",".pptx"},
            new[] {"odp",".odp"}, new[] {"ppt",".ppt"}, new[] {"text",".txt"} }) {
            shell.Activate();
            shell.BeginInvoke((Action)delegate { Key(Keys.N, true); });
            await Wait(() => Application.OpenForms["NewDocument"] != null, "Ctrl+N opened creation chooser");
            var box = Application.OpenForms["NewDocument"];
            var choice = (Button)box.Controls.Find(format[0], true).Single();
            choice.PerformClick();
            await Wait(() => shell.Current != null && !shell.Current.Busy, "New " + format[0], 45000);
            var tab = shell.Current;
            string dest = Path.Combine(evidence, "created" + format[1]);
            Require(tab.Extension == format[1] && await shell.SaveDocument(tab,dest), "Save correct new format");
            if (format[0] == "blank") {
                var acl = Directory.GetAccessControl(tab.Editor.Session);
                var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
                using (var identity = WindowsIdentity.GetCurrent()) {
                    Require(acl.AreAccessRulesProtected && rules.Length == 1 && rules[0].IdentityReference.Equals(identity.User)
                        && rules[0].AccessControlType == AccessControlType.Allow && rules[0].FileSystemRights == FileSystemRights.FullControl
                        && rules[0].InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit),
                        "Only the current user has inheritable access to controller scratch");
                }
            }
            if (format[0] == "text") {
                Require(tab.TextView != null && tab.Editor == null, "Mo Text needs no office controller");
                var prior = File.ReadAllBytes(dest);
                Require(await shell.SaveDocument(tab, dest, "update"), "Update this tab's published file");
                var previous = Directory.GetFiles(evidence, "created.previous-*.txt").Single();
                Require(prior.SequenceEqual(File.ReadAllBytes(previous)), "Exact previous version retained");
                string copy = Path.Combine(evidence, "independent-copy.txt");
                Require(await shell.SaveDocument(tab, copy, "save_copy") && tab.FilePath == dest, "Copy preserves editing target");
                File.AppendAllText(dest, "independent change");
                Require(!await shell.SaveDocument(tab, dest, "update") && File.ReadAllText(dest).Contains("independent change"),
                    "External edit protected from Save");
            }
            Require(await shell.CloseDocument(tab), "Close created file");
            Require(await shell.OpenDocument(dest) && await shell.CloseDocument(shell.Current), "Reopen " + format[1]);
        }
    }

    static async Task<DocumentTab> CreateWriter(Shell shell,string format,string label) {
        shell.Activate();
        shell.BeginInvoke((Action)delegate { Key(Keys.N, true); });
        await Wait(() => Application.OpenForms["NewDocument"] != null, "Open Arabic Writer creation chooser");
        var chooser=Application.OpenForms["NewDocument"];
        var choice=(Button)chooser.Controls.Find(format,true).Single();
        Require(chooser.RightToLeft==RightToLeft.Yes && choice.AccessibilityObject.Name==label,
            "Arabic RTL and accessible creation choice for " + format);
        choice.PerformClick();
        await Wait(()=>shell.Current!=null && !shell.Current.Busy && shell.Current.Child!=IntPtr.Zero,"Create native " + format,45000);
        var tab=shell.Current;
        Require(tab.Extension=="."+format && Shell.IsChild(tab.Surface.Handle,tab.Child),"Embedded Writer frame for " + format);
        return tab;
    }

    static async Task CheckWriterWebRecovery(Shell shell,string evidence,string fixtures,string phase) {
        bool link=phase.EndsWith("-link",StringComparison.Ordinal);
        string ext=phase.Contains("-odt-") ? ".odt" : ".docx";
        string source=ext==".odt" ? Path.Combine(fixtures,"..","windows-writer","preview-two-pages.odt")
            : Path.Combine(fixtures,"writer.docx");
        source=Path.GetFullPath(source);
        byte[] original=File.ReadAllBytes(source);
        Require(await shell.OpenDocument(source),"Open Writer source");
        var tab=shell.Current;
        await TypeWriter(shell,tab,"مستند تجربة "+(link ? "www.iegy.net" : "اختبار"),true);
        Require(NativeKeyboard.EditorFocused(tab),"Writer owns the keyboard before Space");
        Key(Keys.Space);
        bool space=false,nativeLink=false;
        var timer=Stopwatch.StartNew();
        do {
            await Task.Delay(100);
            var state=await tab.Editor.Call(new {cmd="writer_web_state",tab=tab.Id});
            space=(bool)state["space"];nativeLink=(bool)state["linked"];
        } while(timer.ElapsedMilliseconds<5000 && (!space || nativeLink!=link));
        Console.WriteLine("nativeSpace={0} nativeHyperlink={1}",space,nativeLink);
        string saved=Path.Combine(evidence,"saved"+ext);
        Require(await shell.ExportDocument(tab,Path.Combine(evidence,"before-save.pdf")),"Export hyperlink evidence");
        bool published=await shell.SaveDocument(tab,saved);
        Console.WriteLine("save={0} error={1}",published,shell.LastError);
        if(published) {
            await CloseTemplate(shell,tab,"Close saved copy");
            Require(await shell.OpenDocument(saved),"Reopen saved Writer copy");
            tab=shell.Current;
        }
        const string marker="آخر تعديل MoDocsLatest";
        await TypeWriter(shell,tab,marker,true);
        await shell.CheckpointEdits();
        string recovery=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoDocs","Recovery",tab.RecoveryId+ext+".recovery");
        bool latest=false,restored=false,linked=false;
        if(File.Exists(recovery)) {
            string dest=Path.Combine(evidence,"restored"+ext);
            File.WriteAllBytes(dest,ProtectedData.Unprotect(File.ReadAllBytes(recovery),null,DataProtectionScope.CurrentUser));
            var xml=Part(dest,ext==".odt" ? "content.xml" : "word/document.xml");
            latest=String.Concat(xml.DescendantNodes().OfType<XText>().Select(x=>x.Value)).Contains(marker);
            linked=ext==".odt" ? xml.Descendants().Any(x=>x.Name.LocalName=="a" && x.Attributes().Any(a=>a.Name.LocalName=="href" && a.Value.Contains("www.iegy.net"))) :
                Part(dest,"word/_rels/document.xml.rels").Root.Elements().Any(x=>((string)x.Attribute("Type")??"").EndsWith("/hyperlink") &&
                    ((string)x.Attribute("Target")??"").Contains("www.iegy.net"));
            restored=await shell.OpenDocument(dest);
        } else {
            try { await tab.Editor.Call(new {cmd="recovery",tab=tab.Id,generation=-1}); }
            catch(Exception ex) { Console.WriteLine("Recovery controller: "+ex.Message); }
        }
        bool unchanged=original.SequenceEqual(File.ReadAllBytes(source));
        Console.WriteLine("reopenedRecovery={0} latest={1} hyperlink={2} unchangedOriginal={3}",restored,latest,linked,unchanged);
        Require(space && nativeLink==link && published && latest && restored && linked==link && unchanged,"Writer save and latest protected recovery "+phase);
        Require(await shell.SaveDocument(tab,Path.Combine(evidence,"final"+ext)),"Save final test edit");
    }

    static async Task TypeWriter(Shell shell,DocumentTab tab,string value,bool append=false,bool clickPage=false) {
        await shell.FocusTab(tab);
        if(append || clickPage) {
            // A native window focus check can also match a toolbar or another
            // embedded control. Click the page before sending legacy body keys.
            var point=tab.Surface.PointToScreen(new Point(tab.Surface.ClientSize.Width*2/5,
                tab.Surface.ClientSize.Height*2/3));
            Require(Shell.IsChild(tab.Surface.Handle,WindowFromPoint(point)),"Writer document area is visible and hit-testable");
            Require(SetCursorPos(point.X,point.Y),"Move the real pointer into the Writer page");
            mouse_event(2,0,0,0,UIntPtr.Zero);
            mouse_event(4,0,0,0,UIntPtr.Zero);
            await Task.Delay(60);
            await Wait(()=>NativeKeyboard.EditorFocused(tab),"Pointer activated the native Writer document");
        }
        if(append) {
            NativeKeyboard.Send(new NativeKeyboard.KeyStroke {VirtualKey=0x11},
                new NativeKeyboard.KeyStroke {VirtualKey=0x23,Flags=1},
                new NativeKeyboard.KeyStroke {VirtualKey=0x23,Flags=3},
                new NativeKeyboard.KeyStroke {VirtualKey=0x11,Flags=2});
            await Task.Delay(50);
            Key(Keys.Enter);
        }
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Writer owns the keyboard before text input");
        string[] lines=value.Split(new[]{"\r\n"},StringSplitOptions.None);
        for(int line=0;line<lines.Length;line++) {
            if(line>0) {Key(Keys.Enter);await Task.Delay(60);}
            await NativeKeyboard.TypeText(lines[line],35);
        }
        await Wait(()=>tab.Dirty,"Unicode keystrokes modified the native Writer model");
    }

    static async Task ReplaceWriterText(Shell shell,DocumentTab tab,string source,string replacement) {
        await shell.FocusTab(tab);
        Key(Keys.H,true);
        await Wait(()=>Application.OpenForms["WriterSearch"]!=null,"Ctrl+H opens the Writer search dialog");
        var dialog=Application.OpenForms["WriterSearch"];
        Require(dialog.Text=="بحث واستبدال…" && dialog.RightToLeft==RightToLeft.Yes,"Localized RTL Writer search");
        var replace=(Button)dialog.Controls.Find("replace",true).Single();
        var find=(Button)dialog.Controls.Find("find",true).Single();
        var feedback=(Label)dialog.Controls.Find("feedback",true).Single();
        var query=(TextBox)dialog.Controls.Find("query",true).Single();
        query.Text="عبارة غير موجودة";
        find.PerformClick();
        await Wait(()=>feedback.Text=="لم يُعثر على النص."&&!replace.Enabled,"Missing text leaves replacement disabled");
        query.Text=source;
        ((TextBox)dialog.Controls.Find("replacement",true).Single()).Text=replacement;
        find.PerformClick();
        await Wait(()=>feedback.Text=="تم تحديد النص المطابق."&&replace.Enabled,"Find selects a live Writer match");
        replace.PerformClick();
        await Wait(()=>feedback.Text=="تم استبدال النص المحدد."&&!replace.Enabled,"Replace the live selection once");
        ((Button)dialog.Controls.Find("close",true).Single()).PerformClick();
        await Wait(()=>Application.OpenForms["WriterSearch"]==null,"Close Writer search");
    }

    static async Task InsertWriterContent(Shell shell,DocumentTab tab,string comment) {
        shell.BeginInvoke((Action)(async delegate {await shell.Command("writerTable");}));
        await Wait(()=>Application.OpenForms["WriterTable"]!=null,"Open Writer table dialog");
        var table=Application.OpenForms["WriterTable"];
        Require(table.Text=="إدراج جدول…" && table.RightToLeft==RightToLeft.Yes,"Arabic RTL table chooser");
        ((NumericUpDown)table.Controls.Find("columns",true).Single()).Value=3;
        ((Button)table.Controls.Find("confirm",true).Single()).PerformClick();
        await Wait(()=>Application.OpenForms["WriterTable"]==null && !tab.Busy && shell.LastError==null,"Insert bounded Writer table");
        shell.BeginInvoke((Action)(async delegate {await shell.Command("writerComment");}));
        await Wait(()=>Application.OpenForms["WriterComment"]!=null,"Open Writer comment dialog");
        var annotation=Application.OpenForms["WriterComment"];
        Require(annotation.Text=="إضافة تعليق…" && annotation.RightToLeft==RightToLeft.Yes,"Arabic RTL comment chooser");
        ((TextBox)annotation.Controls.Find("comment",true).Single()).Text=comment;
        ((Button)annotation.Controls.Find("confirm",true).Single()).PerformClick();
        await Wait(()=>Application.OpenForms["WriterComment"]==null && !tab.Busy && shell.LastError==null,"Insert Writer comment");
    }

    static async Task CorrectWriterSpelling(Shell shell,DocumentTab tab,string misspelling,string correct) {
        await TypeWriter(shell,tab,misspelling,true);
        var selected=await tab.Editor.Call(new {cmd="writer_search",tab=tab.Id,query=misspelling,
            replacement=(string)null,match_case=true,undo_label=""});
        Require((string)selected["state"]=="found","Select a real spelling fixture in the Writer body");
        await shell.FocusTab(tab);
        Key(Keys.F7,true);
        await Wait(()=>Application.OpenForms["WriterSpell"]!=null,"Ctrl+F7 opens native dictionary suggestions");
        var dialog=Application.OpenForms["WriterSpell"];
        Require(dialog.RightToLeft==RightToLeft.Yes,"Arabic RTL spelling suggestions dialog");
        var input=Children(dialog).OfType<TextBox>().Single();
        var list=Children(dialog).OfType<ListBox>().Single();
        input.Text=correct;
        await Wait(()=>list.Items.Count>0 && list.GetItemText(list.SelectedItem)==correct,"Select the native spelling suggestion");
        Key(Keys.Down);
        await Wait(()=>list.Focused,"Keyboard focus reaches spelling suggestions");
        Key(Keys.Enter);
        await Wait(()=>Application.OpenForms["WriterSpell"]==null && !tab.Busy,"Apply the spelling correction to the native selection");
    }

    static async Task ReviewWriterInsertion(Shell shell,DocumentTab tab,string text,string action) {
        await TypeWriter(shell,tab,text,true);
        var range=await tab.Editor.Call(new {cmd="writer_search",tab=tab.Id,query=text,
            match_case=true,undo_label=""});
        Require((string)range["state"]=="found","Select an actual tracked Arabic insertion");
        var review=(ToolStripDropDownButton)Item(shell,"مراجعة التغييرات");
        review.ShowDropDown();
        Require(review.DropDown.RightToLeft==RightToLeft.Yes,"Arabic review menu is right-to-left");
        review.DropDownItems.Find(action,false).Single().PerformClick();
        review.HideDropDown();
        await Wait(()=>!tab.Busy && shell.LastError==null,"Apply native revision review from the Writer menu");
    }

    static async Task CheckWriterPrint(Shell shell,string evidence,string fixtures) {
        Require(PrinterSettings.InstalledPrinters.Cast<string>().Contains("Microsoft Print to PDF"),
            "The Writer virtual-print gate requires Microsoft Print to PDF");
        var tab=await CreateWriter(shell,"odt","مستند نصي مفتوح (.odt)");
        await TypeWriter(shell,tab,"Mo Writer virtual print\r\nمُستند عربي للطباعة");
        await CheckWriterPreview(shell,tab,evidence,false);
        var original=shell.PrintLauncher;
        try {
            shell.PrintLauncher=(path,isPreview)=>new ProcessStartInfo(Application.ExecutablePath,"virtual-printer \""+path+"\" writer") {
                WorkingDirectory=evidence,UseShellExecute=false,RedirectStandardInput=true
            };
            await shell.PrintTab(tab,false);
            Require(File.Exists(Path.Combine(evidence,"writer-print-output.pdf")) && shell.DiagnosticReport.Contains("print completed"),
                "Writer printed the live snapshot through the Windows virtual driver");
        } finally {shell.PrintLauncher=original;}
        Require(tab.Dirty && await shell.SaveDocument(tab,Path.Combine(evidence,"writer-printed.odt")),
            "Printing preserves the unsaved Writer changes and the original save path");
        await CloseTemplate(shell,tab,"Close the one-page preview and print fixture");

        string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-writer","preview-two-pages.odt"));
        Require(await shell.OpenDocument(source),"Open the verified two-page Writer fixture "+shell.LastError);
        tab=shell.Current;
        string pages=Path.Combine(evidence,"writer-two-preview-pages.pdf");
        Require(await shell.ExportDocument(tab,pages),"Publish the two-page Writer preview source");
        await CheckWriterPreview(shell,tab,evidence,true);
        await CloseTemplate(shell,tab,"Close the two-page preview fixture");
        await CheckPrintRange(evidence,fixtures);
        Console.WriteLine("PASS localized Writer preview and Windows virtual print");
    }

    // PRINT-01: the dialog must offer Pages, and only the selected pages may
    // reach the driver, in order. inspect_print.py reads the page markers.
    static async Task CheckPrintRange(string evidence,string fixtures) {
        string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-writer","print-range-eight-pages.pdf"));
        using(var document=new PdfPrintDocument(source,"MoDocs synthetic")) {
            Require(document.PageCount==8,"Open the eight-page print range fixture");
            using(var dialog=Shell.CreatePrintDialog(document,4)) {
                var range=document.PrinterSettings;
                Require(dialog.AllowSomePages && dialog.AllowCurrentPage && !dialog.AllowSelection,
                    "The print dialog offers page ranges and the current preview page");
                Require(range.MinimumPage==1 && range.MaximumPage==8 && range.FromPage==1 && range.ToPage==8 &&
                    range.PrintRange==PrintRange.AllPages,"The print dialog starts with all eight pages");
            }
            using(var dialog=Shell.CreatePrintDialog(document,-1))
                Require(dialog.AllowSomePages && !dialog.AllowCurrentPage,"Printing from a tab offers ranges without a current page");
            int first,last;
            var check=new PrinterSettings {PrintRange=PrintRange.SomePages,FromPage=9,ToPage=10};
            Require(!PdfPrintDocument.TryResolveRange(check,8,-1,out first,out last),"Reject pages beyond the document");
            check.FromPage=7;check.ToPage=3;
            Require(!PdfPrintDocument.TryResolveRange(check,8,-1,out first,out last),"Reject a reversed page range");
            check.FromPage=0;check.ToPage=2;
            Require(!PdfPrintDocument.TryResolveRange(check,8,-1,out first,out last),"Reject page zero");
            check.FromPage=3;check.ToPage=7;
            Require(PdfPrintDocument.TryResolveRange(check,8,-1,out first,out last) && first==2 && last==6,"Resolve pages 3-7");
            check.PrintRange=PrintRange.CurrentPage;
            Require(PdfPrintDocument.TryResolveRange(check,8,4,out first,out last) && first==4 && last==4,"Resolve the current page");
            Require(!PdfPrintDocument.TryResolveRange(check,8,-1,out first,out last),"Current page needs a shown page");
            check.PrintRange=PrintRange.AllPages;
            Require(PdfPrintDocument.TryResolveRange(check,8,-1,out first,out last) && first==0 && last==7,"Resolve all pages");
            if(!document.PrinterSettings.IsValid) throw new InvalidOperationException("The print range gate requires a Windows printer");
            foreach(var pages in new[] {new[] {3,7},new[] {2,2},new[] {1,8}}) {
                document.CurrentPage=-1;
                var settings=document.PrinterSettings;
                settings.PrintToFile=false;
                settings.PrintRange=pages[0]==1 && pages[1]==8 ? PrintRange.AllPages : PrintRange.SomePages;
                settings.FromPage=pages[0];settings.ToPage=pages[1];
                var controller=new PreviewPrintController();
                document.PrintController=controller;
                await Task.Run((Action)document.Print);
                var output=controller.GetPreviewPageInfo();
                foreach(var page in output) page.Image.Dispose();
                Require(output.Length==pages[1]-pages[0]+1,String.Format("Preview pipeline printed {0} pages for {1}-{2}",output.Length,pages[0],pages[1]));
            }
            foreach(var pages in new[] {new[] {3,7},new[] {2,2}}) {
                var settings=document.PrinterSettings;
                document.PrintController=new StandardPrintController();
                settings.PrinterName="Microsoft Print to PDF";
                settings.PrintRange=PrintRange.SomePages;
                settings.FromPage=pages[0];settings.ToPage=pages[1];
                settings.PrintToFile=true;
                settings.PrintFileName=Path.Combine(evidence,pages[0]==pages[1]
                    ? "print-range-"+pages[0]+".pdf" : "print-range-"+pages[0]+"-"+pages[1]+".pdf");
                await Task.Run((Action)document.Print);
                Require(File.Exists(settings.PrintFileName),"Virtual printer produced "+Path.GetFileName(settings.PrintFileName));
            }
        }
        Console.WriteLine("PASS print dialog page ranges and selected virtual pages");
    }

    static bool PreviewShowsPaper(IntPtr window,bool landscape=false) {
        WindowRect bounds;
        if(!GetWindowRect(window,out bounds) || !IsWindowVisible(window)) return false;
        int width=bounds.Right-bounds.Left, height=bounds.Bottom-bounds.Top, y=(bounds.Top+bounds.Bottom)/2;
        using(var sample=new Bitmap(2,1)) {
            using(var paint=Graphics.FromImage(sample)) {
                paint.CopyFromScreen(bounds.Left+width/2,y,0,0,new Size(1,1));
                paint.CopyFromScreen(bounds.Left+(landscape ? width/2 : width/8),
                    landscape ? bounds.Top+height/8 : y,1,0,new Size(1,1));
            }
            var paper=sample.GetPixel(0,0);
            var canvas=sample.GetPixel(1,0);
            return paper.R>=248 && paper.G>=248 && paper.B>=248 && paper.R-canvas.R>=12;
        }
    }

    static async Task CheckWriterPreview(Shell shell,DocumentTab tab,string evidence,bool multiPage) {
        var preview=shell.PrintTab(tab,true);
        IntPtr window=IntPtr.Zero;
        await Wait(()=>{
            window=VisibleHelperWindow(tab.PrintProcess,null,"معاينة الطباعة");
            return window!=IntPtr.Zero || preview.IsCompleted;
        },"Show actual Writer print preview",45000);
        Require(window!=IntPtr.Zero,"The actual Writer print preview displays the Arabic title");
        await Wait(()=>PreviewShowsPaper(window),"The visible preview contains a rendered paper surface",15000);
        Capture(shell,evidence,multiPage ? "writer-preview-page-one" : "writer-print-preview");
        if(multiPage) {
            await Wait(()=>GetForegroundWindow()==window,"Focus the actual preview window before paging");
            Key(Keys.PageDown);
            await Task.Delay(450);
            await Wait(()=>PreviewShowsPaper(window),"Render the second preview page",15000);
            Capture(shell,evidence,"writer-preview-page-two");
            Key(Keys.PageUp);
            await Task.Delay(450);
            await Wait(()=>PreviewShowsPaper(window),"Render the first preview page again",15000);
            Capture(shell,evidence,"writer-preview-page-one-return");
        }
        Require(PostMessage(window,0x0010,IntPtr.Zero,IntPtr.Zero),"Close the real print preview");
        await Wait(()=>preview.IsCompleted,"Writer print preview dismissed");
        await preview;
        Require(shell.DiagnosticReport.Contains("print-preview completed") && !tab.Busy,"Writer preview leaves its editing tab available");
    }

    static async Task AddOfficePicture(Shell shell,DocumentTab tab,string evidence,string capture,Func<Task> openPicker) {
        string picture=Path.Combine(evidence,capture+".png");
        using(var image=new Bitmap(50,30)) {
            using(var canvas=Graphics.FromImage(image)) canvas.Clear(Color.FromArgb(32,64,110));
            image.SetPixel(8,8,Color.FromArgb(210,85,64));
            image.Save(picture,System.Drawing.Imaging.ImageFormat.Png);
        }
        var finished=new TaskCompletionSource<bool>();
        shell.BeginInvoke((Action)(async delegate {
            try {await openPicker(); finished.TrySetResult(true);}
            catch(Exception error) {finished.TrySetException(error);}
        }));
        IntPtr picker=IntPtr.Zero;
        await Wait(()=>{
            picker=GetForegroundWindow();
            var name=new System.Text.StringBuilder(64);
            uint owner;
            GetWindowThreadProcessId(picker,out owner);
            GetClassName(picker,name,name.Capacity);
            return owner==(uint)Process.GetCurrentProcess().Id && name.ToString()=="#32770";
        },"Open the actual local image picker");
        SendKeys.SendWait("%n");
        IntPtr filename=IntPtr.Zero;
        await Wait(()=>{
            filename=NativeKeyboard.FocusedWindow();
            var name=new System.Text.StringBuilder(64);
            GetClassName(filename,name,name.Capacity);
            return Shell.IsChild(picker,filename) && name.ToString()=="Edit";
        },"The actual file name field owns the keyboard");
        picture=Path.GetFullPath(picture);
        Require(File.Exists(picture),"The synthetic PNG exists at the full local path");
        Key(Keys.A,true);
        await NativeKeyboard.TypeText(picture,10);
        var filenameText=new System.Text.StringBuilder(picture.Length+16);
        GetWindowText(filename,filenameText,filenameText.Capacity);
        Require(filenameText.ToString()==picture,"The native picker contains the full typed PNG path");
        Capture(shell,evidence,capture+"-picker-ready");
        var open=GetDlgItem(picker,1);
        WindowRect button=default(WindowRect);
        Require(open!=IntPtr.Zero && IsWindowVisible(open) && GetWindowRect(open,out button),
            "Locate the actual Open button");
        var point=new Point((button.Left+button.Right)/2,(button.Top+button.Bottom)/2);
        Require(WindowFromPoint(point)==open && SetCursorPos(point.X,point.Y),
            "The real Open button is visible to the pointer");
        mouse_event(2,0,0,0,UIntPtr.Zero);
        mouse_event(4,0,0,0,UIntPtr.Zero);
        await Wait(()=>finished.Task.IsCompleted,"Finish image normalization and insertion after the real picker closes",20000);
        await finished.Task;
        Require(!tab.Busy && shell.LastError==null,"Insert the image into the Office document "+shell.LastError);
    }

    static async Task CheckWriterImage(Shell shell,string evidence) {
        var tab=await CreateWriter(shell,"odt","مستند نصي مفتوح (.odt)");
        await TypeWriter(shell,tab,"Mo Writer picture\r\nصورة داخل المستند");
        await AddOfficePicture(shell,tab,evidence,"writer",()=>shell.Command("writerPicture"));
        string source=Path.Combine(evidence,"writer-with-image.odt");
        Require(await shell.SaveDocument(tab,source),"Publish the Writer picture test document "+shell.LastError);
        XNamespace drawing="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
        XNamespace link="http://www.w3.org/1999/xlink";
        var images=Part(source,"content.xml").Descendants(drawing+"image").ToArray();
        Require(images.Length==1,"The saved ODT contains exactly one real Writer image");
        string asset=(string)images[0].Attribute(link+"href");
        Require(asset.StartsWith("Pictures/",StringComparison.Ordinal),"Writer stores the image inside the ODT package");
        using(var archive=ZipFile.OpenRead(source))
        using(var stream=archive.GetEntry(asset).Open())
        using(var image=new Bitmap(stream)) {
            Require(image.Size==new Size(50,30) && image.GetPixel(8,8).ToArgb()==Color.FromArgb(210,85,64).ToArgb(),
                "Independent image decode preserves the embedded pixels");
        }
        Capture(shell,evidence,"writer-picture-ar");
        await CloseTemplate(shell,tab,"Close the picture fixture");
        Console.WriteLine("PASS real Windows file picker and embedded Writer PNG fidelity");
    }

    static async Task CheckWriterFormatting(Shell shell,DocumentTab tab,string evidence) {
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Writer focus before selecting bilingual text");
        Key(Keys.A,true);
        var format=(ToolStripDropDownButton)Item(shell,"التنسيق");
        format.ShowDropDown();
        Require(format.DropDown.RightToLeft==RightToLeft.Yes,"Arabic Writer formatting menu mirrors correctly");
        var bold=(ToolStripMenuItem)format.DropDownItems.Find("bold",false).Single();
        await Wait(()=>bold.Enabled,"UNO publishes selected Writer text status");
        Require(bold.CheckState==CheckState.Unchecked && bold.AccessibilityObject.Name=="عريض","Native unformatted selection state");
        bold.PerformClick();
        format.HideDropDown();
        await Wait(()=>!tab.Busy && NativeKeyboard.EditorFocused(tab),"Formatting restores native Writer focus");
        format.ShowDropDown();
        bold=(ToolStripMenuItem)format.DropDownItems.Find("bold",false).Single();
        await Wait(()=>bold.Enabled && bold.CheckState==CheckState.Checked,"UNO reports bold after the ribbon command");
        Capture(shell,evidence,"writer-formatting-ar");
        var undo=(ToolStripMenuItem)format.DropDownItems.Find("undo",false).Single();
        Require(undo.Enabled,"Native Undo is available");
        undo.PerformClick();
        format.HideDropDown();
        await Wait(()=>!tab.Busy && NativeKeyboard.EditorFocused(tab),"Undo restores native Writer focus");
        format.ShowDropDown();
        bold=(ToolStripMenuItem)format.DropDownItems.Find("bold",false).Single();
        await Wait(()=>bold.Enabled,"Read formatting after Undo");
        Require(bold.CheckState==CheckState.Unchecked && format.DropDownItems.Find("redo",false).Single().Enabled,
            "Native status reflects undo and redo");
        format.HideDropDown();
        await shell.FocusTab(tab);
        Key(Keys.End);
    }

    static async Task CheckOdt(Shell shell, string evidence) {
        var tab=await CreateWriter(shell,"odt","مستند نصي مفتوح (.odt)");
        await TypeWriter(shell,tab,"Mo Writer 2026\r\nمُستند عربي مع التشكيل");
        await CheckWriterFormatting(shell,tab,evidence);
        const string comment="تعليق على المحتوى";
        await InsertWriterContent(shell,tab,comment);
        var page=(ToolStripDropDownButton)Item(shell,"تخطيط الصفحة");
        page.ShowDropDown();
        Require(page.DropDown.RightToLeft==RightToLeft.Yes,"RTL Writer page menu");
        page.DropDownItems.Find("landscape",false).Single().PerformClick();
        await Wait(()=>!tab.Busy && shell.LastError==null,"Apply Writer landscape layout");
        string source=Path.Combine(evidence,"writer-ar.odt");
        Require(await shell.SaveDocument(tab,source),"Publish Writer-generated ODT " + shell.LastError);
        XNamespace text="urn:oasis:names:tc:opendocument:xmlns:text:1.0";
        XNamespace table="urn:oasis:names:tc:opendocument:xmlns:table:1.0";
        XNamespace office="urn:oasis:names:tc:opendocument:xmlns:office:1.0";
        XNamespace style="urn:oasis:names:tc:opendocument:xmlns:style:1.0";
        Require(Part(source,"styles.xml").Descendants(style+"page-layout-properties")
            .Any(props=>(string)props.Attribute(style+"print-orientation")=="landscape" &&
                (string)props.Attribute(style+"writing-mode")=="rl-tb"),
            "The saved Arabic ODF page is landscape and right-to-left");
        var sourceXml=Part(source,"content.xml");
        var grid=sourceXml.Descendants(table+"table").Single();
        Require(grid.Descendants(table+"table-row").Sum(row=>(int?)row.Attribute(table+"number-rows-repeated")??1)==2 &&
            grid.Descendants(table+"table-column").Sum(column=>(int?)column.Attribute(table+"number-columns-repeated")??1)==3,
            "Independent ODF inspection finds the 2 × 3 table");
        Require(sourceXml.Descendants(office+"annotation").Any(item=>item.Value.Contains(comment)),"ODF preserves the Arabic comment");
        var paragraphs=WriterParagraphs(sourceXml,text,office);
        Require(paragraphs.Contains("Mo Writer 2026") && paragraphs.Contains("مُستند عربي مع التشكيل"),
            "Independent ODF inspection preserves both logical paragraphs and Arabic marks: " +
            String.Join(" | ",paragraphs.Select(p=>p+" ["+String.Join(" ",p.Select(ch=>((int)ch).ToString("X4")))+"]")));
        byte[] before=File.ReadAllBytes(source);
        await CloseTemplate(shell,tab,"Close new ODT");

        Require(await shell.OpenDocument(source),"Reopen the saved ODT " + shell.LastError);
        tab=shell.Current;
        Require(!tab.ReadOnly && Shell.IsChild(tab.Surface.Handle,tab.Child),"Reopened ODT remains editable in Writer");
        const string second="مراجعة ثانية";
        await TypeWriter(shell,tab,second,true);
        string beforeSearch=Path.Combine(evidence,"writer-before-search.odt");
        Require(await shell.SaveDocument(tab,beforeSearch,"save_copy"),"Capture the live body before searching");
        Require(WriterParagraphs(Part(beforeSearch,"content.xml"),text,office).Contains(second),
            "Physical keyboard edit placed the search marker in the Writer body");
        const string edited="مراجعة نهائية";
        await ReplaceWriterText(shell,tab,second,edited);
        var tracking=(ToolStripButton)Item(shell,"تعقّب التغييرات");
        tracking.PerformClick();
        await Wait(()=>tracking.Checked && !tab.Busy,"Turn on editable Writer tracking");
        await TypeWriter(shell,tab,"تغيير متعقّب",true);
        await CorrectWriterSpelling(shell,tab,"العرببية","العربية");
        await ReviewWriterInsertion(shell,tab,"مراجعة مقبولة","accept");
        await ReviewWriterInsertion(shell,tab,"مراجعة مرفوضة","reject");
        await shell.CheckpointEdits();
        string recovery=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoDocs","Recovery",tab.RecoveryId+".odt.recovery");
        Require(File.Exists(recovery),"Dirty ODT writes a protected recovery checkpoint");
        Capture(shell,evidence,"writer-odt-ar");
        string pdf=Path.Combine(evidence,"writer-ar.pdf");
        Require(await shell.ExportDocument(tab,pdf) && tab.Dirty,"Export live ODT to PDF and retain the dirty state");
        string copy=Path.Combine(evidence,"writer-edited.odt");
        Require(await shell.SaveDocument(tab,copy),"Save reopened ODT to a new file " + shell.LastError);
        var copiedXml=Part(copy,"content.xml");
        paragraphs=WriterParagraphs(copiedXml,text,office);
        Require(paragraphs.Contains("مُستند عربي مع التشكيل") && paragraphs.Contains(edited) && !paragraphs.Contains(second) &&
            before.SequenceEqual(File.ReadAllBytes(source)),"Edited ODT copy preserves both Arabic paragraphs and the original bytes");
        Require(copiedXml.Descendants(text+"changed-region").Any(revision=>revision.Element(text+"insertion")!=null) &&
            paragraphs.Contains("تغيير متعقّب"),"ODF preserves the visible Arabic insertion and tracks it");
        Require(paragraphs.Contains("العربية") && !paragraphs.Contains("العرببية"),"Saved Writer body contains the applied Arabic spelling correction");
        Require(paragraphs.Contains("مراجعة مقبولة") && !paragraphs.Contains("مراجعة مرفوضة"),
            "The actual review menu accepts one Arabic insertion and rejects another");
        await CloseTemplate(shell,tab,"Close edited ODT");
        Console.WriteLine("PASS Arabic Writer ODT creation, keyboard edit, reopen, protected recovery, export and package inspection");
    }

    static string[] WriterParagraphs(XDocument document,XNamespace text,XNamespace office) {
        var body=new XDocument(document);
        body.Descendants(office+"annotation").Remove();
        body.Descendants(text+"tracked-changes").Remove();
        return body.Descendants(text+"p").Select(p=>p.Value).ToArray();
    }

    static async Task<string> ReadLegacyWriter(DocumentTab tab,string evidence,string fixtures,string stage) {
        var text=await RunNativeModelProbe(tab,fixtures,"writer_native_read.py",
            stage);
        string body=new System.Text.UTF8Encoding(false,true).GetString(Convert.FromBase64String(text.Trim()));
        File.WriteAllText(Path.Combine(evidence,stage+".txt"),body);
        Console.WriteLine("{0}: {1}",stage,String.Join(" ",body.Select(ch=>((int)ch).ToString("X4"))));
        return body.Replace("\r\n","\n");
    }

    static async Task CheckLegacyWriterStages(Shell shell,string evidence,string fixtures,string format) {
        bool rtf=format=="rtf";
        string name=rtf ? "RTF" : "DOC";
        string first="Mo Writer "+name+"\r\n"+(rtf ? "مُستند عربي" : "مُستند وورد عربي");
        string edit=rtf ? "تعديل محفوظ" : "تعديل وورد محفوظ";
        string expected=first.Replace("\r\n","\n");
        string source=Path.Combine(evidence,"writer-ar."+format);
        string copy=Path.Combine(evidence,"writer-edited."+format);
        var tab=await CreateWriter(shell,format,rtf ? "تنسيق نص منسّق (.rtf)" : "مستند وورد ٩٧–٢٠٠٣ (.doc)");
        await TypeWriter(shell,tab,first,clickPage:true);
        string typed=await ReadLegacyWriter(tab,evidence,fixtures,"01-typed");
        await Wait(()=>!tab.Busy,"Writer ready for its first save");
        Require(await shell.SaveDocument(tab,source),"Save the initial "+name+" "+shell.LastError);
        byte[] original=File.ReadAllBytes(source);
        string richEdit=null;
        if(rtf) {
            using(var reader=new RichTextBox()) {
                reader.LoadFile(source,RichTextBoxStreamType.RichText);
                richEdit=reader.Text.Replace("\r\n","\n").TrimEnd('\n');
                File.WriteAllText(Path.Combine(evidence,"02-saved-richedit.txt"),richEdit);
            }
        }
        await CloseTemplate(shell,tab,"Close initial "+name);
        Require(await shell.OpenDocument(source),"Reopen the initial "+name+" "+shell.LastError);
        tab=shell.Current;
        string reopened=await ReadLegacyWriter(tab,evidence,fixtures,"03-reopened");
        await TypeWriter(shell,tab,edit,true);
        string edited=await ReadLegacyWriter(tab,evidence,fixtures,"04-edited");
        await Wait(()=>!tab.Busy,"Writer ready to save the edit");
        Require(await shell.SaveDocument(tab,copy),"Save the edited copy "+name+" "+shell.LastError);
        await CloseTemplate(shell,tab,"Close edited "+name);
        Require(await shell.OpenDocument(copy),"Reopen the edited "+name+" "+shell.LastError);
        string final=await ReadLegacyWriter(shell.Current,evidence,fixtures,"05-edited-reopened");
        await CloseTemplate(shell,shell.Current,"Close verified "+name);
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"Protect the initial "+name+" bytes");
        Console.WriteLine("{0}: typed={1}, RichEdit={2}, reopened={3}, edited={4}, editedReopened={5}",
            name,typed==expected,rtf ? (richEdit==expected).ToString() : "see independent DOC inspection",
            reopened==expected,edited==expected+"\n"+edit,final==expected+"\n"+edit);
        Require(typed==expected && (!rtf || richEdit==expected) && reopened==expected &&
            edited==expected+"\n"+edit && final==expected+"\n"+edit,"Exact Arabic round trip in "+name);
    }

    static async Task CheckRtf(Shell shell, string evidence) {
        var tab=await CreateWriter(shell,"rtf","تنسيق نص منسّق (.rtf)");
        const string first="Mo Writer RTF\r\nمُستند عربي";
        const string second="تعديل محفوظ";
        await TypeWriter(shell,tab,first,clickPage:true);
        string source=Path.Combine(evidence,"writer-ar.rtf");
        Require(await shell.SaveDocument(tab,source),"Publish Writer-generated RTF " + shell.LastError);
        var original=File.ReadAllBytes(source);
        await CloseTemplate(shell,tab,"Close new RTF");
        Require(await shell.OpenDocument(source),"Reopen the saved RTF " + shell.LastError);
        tab=shell.Current;
        await TypeWriter(shell,tab,second,true);
        string copy=Path.Combine(evidence,"writer-edited.rtf");
        Require(await shell.SaveDocument(tab,copy),"Save reopened RTF " + shell.LastError);
        using(var reader=new RichTextBox()) {
            reader.LoadFile(copy,RichTextBoxStreamType.RichText);
            Require(reader.Text.Contains("Mo Writer RTF") && reader.Text.Contains("مُستند عربي") && reader.Text.Contains(second),
                "Windows RichEdit independently reads the bilingual edited RTF: " +
                String.Join(" ",reader.Text.Select(ch=>((int)ch).ToString("X4"))));
        }
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"RTF edit preserves the original bytes");
        await CloseTemplate(shell,tab,"Close edited RTF");
        Console.WriteLine("PASS Arabic Writer RTF create, edit, reopen and independent RichEdit inspection");
    }

    static async Task CheckDoc(Shell shell,string evidence) {
        const string arabic="مُستند وورد عربي";
        const string edit="تعديل وورد محفوظ";
        var tab=await CreateWriter(shell,"doc","مستند وورد ٩٧–٢٠٠٣ (.doc)");
        await TypeWriter(shell,tab,"Mo Writer DOC\r\n"+arabic,clickPage:true);
        string source=Path.Combine(evidence,"writer-ar.doc");
        Require(await shell.SaveDocument(tab,source),"Publish legacy Word document " + shell.LastError);
        var original=File.ReadAllBytes(source);
        await CloseTemplate(shell,tab,"Close new binary Word document");
        Require(await shell.OpenDocument(source),"Reopen protected binary Word document " + shell.LastError);
        tab=shell.Current;
        await TypeWriter(shell,tab,edit,true);
        string copy=Path.Combine(evidence,"writer-edited.doc");
        Require(await shell.SaveDocument(tab,copy),"Publish an edited Word copy " + shell.LastError);
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"Legacy Word edit preserves the original bytes");
        await CloseTemplate(shell,tab,"Close edited binary Word document");
        Require(await shell.OpenDocument(copy),"Reopen the edited legacy copy " + shell.LastError);
        tab=shell.Current;
        Clipboard.Clear();
        await shell.FocusTab(tab);
        Key(Keys.A,true);
        Key(Keys.C,true);
        await Wait(()=>{
            string text=Clipboard.GetText();
            return text.Contains("Mo Writer DOC") && text.Contains(arabic) && text.Contains(edit);
        },"Reopened binary Word document retained all logical bilingual text");
        await CloseTemplate(shell,tab,"Close verified binary Word document");
        Console.WriteLine("PASS Arabic Writer DOC create, edit, protected copy and native round trip");
    }

    static async Task CheckWriterTemplates(Shell shell,string evidence,string fixtures) {
        string folder=Path.GetFullPath(Path.Combine(fixtures,"..","windows-writer"));
        foreach(var format in new[]{new[]{".ott",".odt","content.xml"},new[]{".dotx",".docx","word/document.xml"}}) {
            string source=Path.Combine(folder,"bilingual"+format[0]);
            byte[] original=File.ReadAllBytes(source);
            Require(await shell.OpenDocument(source),"Load the protected Writer template " + format[0] + " " + shell.LastError);
            var tab=shell.Current;
            Require(tab.Extension==format[1] && !tab.HasSaveTarget && !tab.ReadOnly && Shell.IsChild(tab.Surface.Handle,tab.Child),
                "Template creates an editable document of the matching format");
            string output=Path.Combine(evidence,"created-from-template"+format[1]);
            Require(await shell.SaveDocument(tab,output),"Save the new template-based document " + shell.LastError);
            var text=Part(output,format[2]).Root.Value;
            Require(text.Contains("Mo Writer bilingual document") && text.Contains("مُستند عربي تجريبي") &&
                original.SequenceEqual(File.ReadAllBytes(source)),"Template creation preserves bilingual content and the original bytes");
            await CloseTemplate(shell,tab,"Close the new template-based document");
            Console.WriteLine("PASS Writer created {0} from protected {1} template",format[1],format[0]);
        }
    }

    static async Task CheckImage(Shell shell, string evidence) {
        var source = Path.Combine(evidence,"transparent.png");
        using (var bmp = new Bitmap(20,12)) {
            bmp.SetPixel(4,5,Color.FromArgb(128,255,0,0));
            bmp.Save(source,System.Drawing.Imaging.ImageFormat.Png);
        }
        Require(await shell.OpenDocument(source), "Open transparent PNG");
        var tab = shell.Current;
        var bar = Children(tab.ImageView).OfType<ToolStrip>().Single();
        var rotate = bar.Items.Cast<ToolStripItem>().Single(i => i.Text == "Rotate 90°" || i.Text == "تدوير");
        rotate.PerformClick();
        await Wait(() => !tab.Busy && tab.Dirty,"Rotate image");
        var undo = bar.Items.Cast<ToolStripItem>().Single(i => i.Text == "Undo" || i.Text == "تراجع");
        undo.PerformClick(); await Wait(() => !tab.Busy && !tab.Dirty,"Undo image edit");
        var redo = bar.Items.Cast<ToolStripItem>().Single(i => i.Text == "Redo" || i.Text == "إعادة");
        redo.PerformClick(); await Wait(() => !tab.Busy && tab.Dirty,"Redo image edit");
        var flip = bar.Items.Cast<ToolStripItem>().Single(i => i.Text == "Flip horizontally" || i.Text == "انعكاس");
        flip.PerformClick();
        await Wait(() => !tab.Busy && tab.ImageView.Revision == 4, "Flip rotated image");
        await shell.CheckpointEdits();
        string recovery = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoDocs", "Recovery", tab.RecoveryId + ".png.recovery");
        byte[] encrypted = File.ReadAllBytes(recovery);
        byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        using (var stream = new MemoryStream(plain))
        using (var restored = new Bitmap(stream)) {
            Require(!encrypted.SequenceEqual(plain) && restored.RawFormat.Guid == System.Drawing.Imaging.ImageFormat.Png.Guid
                && restored.Size == new Size(12,20) && restored.GetPixel(5,4).A == 128, "Protected edited image recovery");
        }
        var jpeg = Path.Combine(evidence, "edited-copy.jpeg");
        await tab.ImageView.PublishImage(jpeg, true, true);
        using (var converted = new Bitmap(jpeg)) {
            var white = converted.GetPixel(0,19);
            Require(tab.FilePath == source && tab.Dirty && converted.RawFormat.Guid == System.Drawing.Imaging.ImageFormat.Jpeg.Guid
                && converted.Size == new Size(12,20) && white.A == 255 && Math.Min(white.R, Math.Min(white.G, white.B)) >= 245,
                "JPEG copy flattens onto white and preserves editing target");
        }
        undo.PerformClick(); await Wait(() => !tab.Busy && tab.ImageView.Revision == 5, "Undo flip");
        var output = Path.Combine(evidence,"rotated.png");
        await tab.ImageView.PublishImage(output,false,false);
        Require(await shell.CloseDocument(tab),"Close saved image");
        Require(!File.Exists(recovery), "Clean close removed image recovery");
        using (var original = new Bitmap(source))
        using (var result = new Bitmap(output)) {
            Require(original.Size == new Size(20,12) && original.GetPixel(4,5).A == 128,"Source pixel preserved");
            Require(result.Size == new Size(12,20) && result.GetPixel(6,4).A == 128 && result.GetPixel(0,0).A == 0,"Rotated alpha");
        }
    }

    static async Task CheckPrintParentExit(string pdf) {
        var start = new ProcessStartInfo(Application.ExecutablePath, "preview-parent \"" + pdf + "\"") {
            UseShellExecute = false, RedirectStandardOutput = true
        };
        using (var owner = Process.Start(start)) {
            try {
                var line = owner.StandardOutput.ReadLineAsync();
                await Wait(() => line.IsCompleted, "Parent launched preview helper");
                using (var helper = Process.GetProcessById(Int32.Parse(await line))) {
                    // Keep the same process handle through termination. .NET Framework does not
                    // expose ExitCode on a Process obtained by ID unless it owns a process handle.
                    var handle = helper.Handle;
                    await Wait(() => VisibleHelperWindow(helper,null) != IntPtr.Zero, "Preview visible before owner termination", 15000);
                    owner.Kill();
                    await Wait(() => helper.HasExited, "Preview reaped after owner termination", 5000);
                    uint exitCode;
                    if (!GetExitCodeProcess(handle, out exitCode)) throw new System.ComponentModel.Win32Exception();
                    Require(exitCode == 4, "Helper observed the exact parent's exit, exit code " + exitCode);
                }
            } finally { if (!owner.HasExited) owner.Kill(); }
        }
    }

    static ProcessStartInfo StalledPrinter(string path, bool preview) {
        return new ProcessStartInfo(Application.ExecutablePath, "stalled-printer") {
            UseShellExecute = false, RedirectStandardInput = true
        };
    }

    static async Task CheckSheetFormatPrints(Shell shell,string evidence,string fixtures)
    {
        string sources=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets"));
        var files=new[] { Path.Combine(sources,"budget.xltx"),Path.Combine(evidence,"budget-from-template.xlsx"),
            Path.Combine(sources,"budget.ots"),Path.Combine(evidence,"edited-budget.ods"),
            Path.Combine(evidence,"edited-budget.xls"),Path.Combine(evidence,"edited-literal.csv"),
            Path.Combine(evidence,"edited-literal.tsv") };
        var launcher=shell.PrintLauncher;
        try {
            foreach(string file in files) {
                byte[] original=File.ReadAllBytes(file);
                Require(await shell.OpenDocument(file),"Open spreadsheet print source " + file);
                var tab=shell.Current;
                string folder=Directory.CreateDirectory(Path.Combine(evidence,"sheet-print",Path.GetExtension(file).Substring(1))).FullName;
                shell.PrintLauncher=(snapshot,preview)=>new ProcessStartInfo(Application.ExecutablePath,
                    "virtual-printer \""+snapshot+"\"") {
                    WorkingDirectory=folder,UseShellExecute=false,RedirectStandardInput=true
                };
                Require(await shell.ExportDocument(tab,Path.Combine(folder,"export.pdf")),"Export spreadsheet to PDF " + shell.LastError);
                await shell.PrintTab(tab,false);
                Require(File.Exists(Path.Combine(folder,"calc-print-output.pdf")),"Print spreadsheet " + shell.LastError);
                await CloseTemplate(shell,tab,"Close printed " + Path.GetExtension(file));
                Require(original.SequenceEqual(File.ReadAllBytes(file)),"Spreadsheet print/export preserves input bytes");
            }
        } finally {shell.PrintLauncher=launcher;}
    }

    static async Task CheckPrintLifecycle(Shell shell, string evidence, string fixtures) {
        string source = Path.Combine(fixtures, "calc.xlsx");
        Require(await shell.OpenDocument(source), "Open XLSX for printing");
        var tab = shell.Current;
        if (new PrinterSettings().IsValid) {
            await CheckPrintParentExit(Path.GetFullPath(Path.Combine(fixtures, "..", "pdf", "bilingual.pdf")));
            for (int attempt = 0; attempt < 2; attempt++) {
                var printing = shell.PrintTab(tab,false);
                IntPtr dialog = IntPtr.Zero;
                await Wait(() => {
                    dialog = VisibleHelperWindow(tab.PrintProcess,"#32770");
                    return dialog != IntPtr.Zero || printing.IsCompleted;
                }, "Native print dialog opened for XLSX", 45000);
                Require(dialog != IntPtr.Zero, "Print helper exited before displaying its dialog: " + shell.LastError);
                Require(!tab.Busy, "The dialog released the editing tab");
                Require(PostMessage(dialog, 0x0111, new IntPtr(2), IntPtr.Zero), "Cancel native print dialog");
                await Wait(() => printing.IsCompleted, "Print dialog responded to Cancel", 10000);
                await printing;
                Require(shell.DiagnosticReport.Contains("print cancelled"), "Print cancellation recorded");
            }
        }
        var realLauncher = shell.PrintLauncher;
        var normalDeadline = shell.PrintDeadline;
        try {
            if (PrinterSettings.InstalledPrinters.Cast<string>().Contains("Microsoft Print to PDF")) {
                shell.PrintLauncher = (path, preview) => new ProcessStartInfo(Application.ExecutablePath, "virtual-printer \"" + path + "\"") {
                    WorkingDirectory = evidence, UseShellExecute = false, RedirectStandardInput = true
                };
                await shell.PrintTab(tab,false);
                Require(File.Exists(Path.Combine(evidence,"calc-print-output.pdf")) &&
                    shell.DiagnosticReport.Contains("print completed"), "Live Calc snapshot printed by supervised child");
                var close = shell.CloseDocument(tab);
                await Wait(() => close.IsCompleted, "Immediate close after actual XLSX print", 10000);
                Require(await close && tab.IsDisposed, "Close printed XLSX tab");
                Require(await shell.OpenDocument(source), "Reopen printed XLSX for the timeout and cancellation tests");
                tab = shell.Current;
            }
            shell.PrintLauncher = StalledPrinter;
            shell.PrintDeadline = TimeSpan.FromMilliseconds(600);
            await shell.PrintTab(tab,false);
            Require(shell.LastError == "PrintTimeout" && !tab.Busy && tab.PrintProcess == null, "Stalled driver deadline");
            shell.PrintDeadline = normalDeadline;
            var stalled = shell.PrintTab(tab,true);
            await Wait(() => tab.PrintProcess != null, "Start second print helper",45000);
            Require(await shell.CloseDocument(tab), "Immediately close XLSX with blocked preview");
            await stalled;
            shell.PrintLauncher = (path, preview) => new ProcessStartInfo(Application.ExecutablePath, "no-printer") {
                UseShellExecute = false, RedirectStandardInput = true
            };
            Require(await shell.OpenDocument(source), "Reopen after cancelled driver");
            await shell.PrintTab(shell.Current,false);
            Require(shell.LastError == "PrinterUnavailable", "Unavailable printer is reported");
            Require(await shell.CloseDocument(shell.Current), "Close after unavailable printer");
        } finally { shell.PrintLauncher = realLauncher; shell.PrintDeadline = normalDeadline; }
        System.Threading.Thread.Sleep(14500); // test-only UI stall, while the journal watchdog keeps running
        await Wait(() => shell.DiagnosticReport.Contains("ui responsive"), "Watchdog recorded UI recovery");
        string log = Path.Combine(evidence,"print-journal.txt");
        shell.ExportDiagnosticReport(log);
        string report = File.ReadAllText(log);
        Require(report.Contains("ui unresponsive") && report.Contains("previous-session abnormal-exit"), "Unresponsive and terminated sessions reported");
        Require(report.Contains("print snapshot-ready") && report.Contains("print failure") &&
            report.Contains("print-preview cancelled") && report.Contains("available-MiB=") && !report.Contains(source), "Persistent private print diagnostics");
        Require(report.Contains("error PrintTimeout") && report.Contains("error PrinterUnavailable"), "Print causes survive diagnostic export");
        try {
            shell.ExportDiagnosticReport(log);
            throw new InvalidOperationException("Diagnostic export replaced an existing file");
        } catch (IOException) {
            Require(File.ReadAllText(log) == report, "Existing diagnostic bytes preserved");
        }
        Console.WriteLine("PASS XLSX print cancellation, timeout, immediate close and unavailable printer");
    }

    static async Task WaitForCalcCell(DocumentTab tab,int column,int row,int? endColumn=null,int? endRow=null,string sheet=null)
    {
        var clock=Stopwatch.StartNew();
        int actualColumn=-1,actualRow=-1,actualEndColumn=-1,actualEndRow=-1;
        string actualSheet=null;
        do {
            var result=await tab.Editor.Call(new {cmd="calc_selection",tab=tab.Id});
            actualSheet=result.ContainsKey("sheet") ? (string)result["sheet"] : null;
            actualColumn=Convert.ToInt32(result["column"]);
            actualRow=Convert.ToInt32(result["row"]);
            actualEndColumn=Convert.ToInt32(result["endColumn"]);
            actualEndRow=Convert.ToInt32(result["endRow"]);
            if(actualColumn==column && actualRow==row && actualEndColumn==(endColumn ?? column) &&
                actualEndRow==(endRow ?? row) && (sheet==null || actualSheet==sheet)) return;
            await Task.Delay(40);
        } while(clock.ElapsedMilliseconds<10000);
        throw new InvalidOperationException(String.Format("Expected range ({0},{1})-({2},{3}), found ({4},{5})-({6},{7}) on {8}",
            column,row,endColumn ?? column,endRow ?? row,actualColumn,actualRow,actualEndColumn,actualEndRow,actualSheet));
    }

    static async Task CheckCalcTemplate(Shell shell,string evidence,string fixtures)
    {
        string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets","budget.xltx"));
        byte[] original=File.ReadAllBytes(source);
        Require(await shell.OpenDocument(source),"Open the protected Calc template " + shell.LastError);
        var tab=shell.Current;
        Require(tab.Extension==".xlsx" && !tab.HasSaveTarget && !tab.ReadOnly && Shell.IsChild(tab.Surface.Handle,tab.Child),
            "Template creates an editable embedded workbook");
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus the Calc template");
        Key(Keys.Home,true);
        var menu=Children(shell).OfType<ToolStrip>().SelectMany(bar=>bar.Items.OfType<ToolStripDropDownButton>())
            .Single(item=>item.Name=="calcFormatting");
        menu.ShowDropDown();
        var wrap=(ToolStripMenuItem)menu.DropDownItems.Find("wrap",false).Single();
        await Wait(()=>wrap.Enabled,"Read native Calc formatting state");
        Require(wrap.CheckState==CheckState.Unchecked,"Initial A1 text is unwrapped");
        Require(menu.DropDownItems.Find("percent",false).Single().Enabled &&
            menu.DropDownItems.Find("currency",false).Single().Enabled,"Calc exposes native number formats");
        wrap.PerformClick();
        menu.HideDropDown();
        await Wait(()=>!tab.Busy && NativeKeyboard.EditorFocused(tab),"Restore Calc focus after wrapping text");
        menu.ShowDropDown();
        wrap=(ToolStripMenuItem)menu.DropDownItems.Find("wrap",false).Single();
        await Wait(()=>wrap.Enabled && wrap.Checked,"Native selection reports wrapped text");
        Capture(shell,evidence,"calc-cell-formatting");
        menu.HideDropDown();
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus Calc before selecting B2");
        await SelectCalcCell(tab,1,1);
        menu.ShowDropDown();
        var freeze=(ToolStripMenuItem)menu.DropDownItems.Find("freeze",false).Single();
        await Wait(()=>freeze.Enabled,"Read native Calc freeze state");
        Require(freeze.CheckState==CheckState.Unchecked,"Budget starts without frozen panes");
        freeze.PerformClick();
        menu.HideDropDown();
        await Wait(()=>!tab.Busy && NativeKeyboard.EditorFocused(tab),"Restore Calc focus after freezing panes");
        menu.ShowDropDown();
        freeze=(ToolStripMenuItem)menu.DropDownItems.Find("freeze",false).Single();
        await Wait(()=>freeze.Enabled && freeze.Checked,"Native selection reports frozen rows and columns");
        menu.HideDropDown();
        string copy=Path.Combine(evidence,"budget-from-template.xlsx");
        Require(await shell.SaveDocument(tab,copy),"Publish the new workbook " + shell.LastError);
        var cell=Part(copy,"xl/worksheets/sheet1.xml").Descendants().Single(x=>x.Name.LocalName=="c" && (string)x.Attribute("r")=="B4");
        Require(cell.Elements().Any(x=>x.Name.LocalName=="f" && x.Value=="SUM(B2:B3)") &&
            cell.Elements().Any(x=>x.Name.LocalName=="v" && x.Value=="13"),"Published workbook preserves the calculated budget");
        var a1=Part(copy,"xl/worksheets/sheet1.xml").Descendants().Single(x=>x.Name.LocalName=="c" && (string)x.Attribute("r")=="A1");
        int style=(int)a1.Attribute("s");
        var cellFormats=Part(copy,"xl/styles.xml").Descendants().Single(x=>x.Name.LocalName=="cellXfs");
        Require(cellFormats.Elements().ElementAt(style).Elements().Any(x=>x.Name.LocalName=="alignment" &&
            (bool?)x.Attribute("wrapText")==true),"Saved A1 style retains native Wrap Text");
        var pane=Part(copy,"xl/worksheets/sheet1.xml").Descendants().Single(x=>x.Name.LocalName=="pane");
        Require((string)pane.Attribute("state")=="frozen" && (string)pane.Attribute("topLeftCell")=="B2" &&
            (double?)pane.Attribute("xSplit")==1 && (double?)pane.Attribute("ySplit")==1,
            "Saved B2 freeze retains the first row and first column");
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"Calc template bytes preserved");
        await CloseTemplate(shell,tab,"Close new workbook");
        Require(await shell.OpenDocument(copy),"Reopen the calculated workbook " + shell.LastError);
        Capture(shell,evidence,"reopened-budget");
        await CloseTemplate(shell,shell.Current,"Close reopened workbook");
        Console.WriteLine("PASS protected XLTX creation, formula result and XLSX reopen");
    }

    static Task ClickCalcCommand(Shell shell,DocumentTab tab,string action,bool enableOnly=false)
    {
        return ClickFormattingCommand(shell,tab,"calcFormatting",action,enableOnly);
    }

    static async Task ClickFormattingCommand(Shell shell,DocumentTab tab,string menuName,string action,bool enableOnly=false)
    {
        var menu=Children(shell).OfType<ToolStrip>().SelectMany(bar=>bar.Items.OfType<ToolStripDropDownButton>())
            .Single(item=>item.Name==menuName);
        await Wait(()=>shell.Current==tab && !tab.Busy && menu.Enabled,"Open document menu for " + action);
        menu.ShowDropDown();
        var command=(ToolStripMenuItem)menu.DropDownItems.Find(action,false).Single();
        try {await Wait(()=>command.Enabled && !tab.Busy,"Enable document command " + action);}
        catch {
            Console.WriteLine("Menu action={0} file={1} current={2} busy={3} focus={4} enabled={5} error={6}",
                action,tab.Extension,shell.Current==tab,tab.Busy,NativeKeyboard.EditorFocused(tab),command.Enabled,shell.LastError);
            throw;
        }
        if(!enableOnly || !command.Checked) command.PerformClick();
        menu.HideDropDown();
        await Wait(()=>!tab.Busy,"Complete document command " + action);
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Restore editor focus after " + action);
    }

    static async Task<bool> ClickSlideArabicCommand(Shell shell,string action,string character=null)
    {
        var tab=shell.Current;
        await Wait(()=>!tab.Busy && shell.arabicMenu.Enabled,"Enable the Mo Arabic toolbar");
        var menu=shell.arabicMenu;
        menu.ShowDropDown();
        var items=character==null ? menu.DropDownItems :
            ((ToolStripMenuItem)menu.DropDownItems.Find("diacritics",false).Single()).DropDownItems;
        var command=(ToolStripMenuItem)items.Find(character==null ? action : "insert-"+character,false).Single();
        menu.HideDropDown();
        await Task.Yield();
        command.PerformClick();
        await Wait(()=>!tab.Busy && (NativeKeyboard.EditorFocused(tab) || shell.LastError!=null),
            "Finish Mo Arabic toolbar command " + action);
        return shell.ArabicCommandState==action+": ok";
    }

    static async Task<bool> EditArabicObjectText(Shell shell,string action,string character,bool confirm,bool slide=false)
    {
        string picker=slide ? "ArabicSlideText" : "ArabicCellText";
        var tab=shell.Current;
        Console.WriteLine("Arabic action={0} confirm={1} tab={2} busy={3} focused={4} readOnly={5}",
            action,confirm,tab.Id,tab.Busy,NativeKeyboard.EditorFocused(tab),tab.ReadOnly);
        var edited=slide ? ClickSlideArabicCommand(shell,action,character) : shell.ArabicEdit(action,character);
        await Wait(()=>Application.OpenForms[picker]!=null || edited.IsCompleted,"Open the text picker");
        var dialog=Application.OpenForms[picker];
        if(dialog==null) Console.WriteLine("Arabic result={0} state={1} error={2}",await edited,shell.ArabicCommandState,shell.LastError);
        Require(dialog!=null,"Expected one editable cell or slide text shape");
        var text=(TextBoxBase)dialog.Controls.Find(slide ? "slideText" : "cellText",true).Single();
        int start=text.Text.IndexOf("م",StringComparison.Ordinal);
        Require(start>=0,"Locate the Arabic word in the mixed text");
        if(action=="clear") text.Select(start,"مُهندس".Length);
        else text.Select(start+1,0);
        Console.WriteLine("Picker offsets start={0} length={1} expectedStart={2}",text.SelectionStart,text.SelectionLength,start);
        ((Button)dialog.Controls.Find("apply",true).Single()).PerformClick();
        if(action=="clear") {
            await Wait(()=>Application.OpenForms["ArabicPreview"]!=null || edited.IsCompleted,"Preview the selected marks");
            var preview=Application.OpenForms["ArabicPreview"];
            if(preview==null) Console.WriteLine("Arabic preview result={0} state={1} error={2}",await edited,shell.ArabicCommandState,shell.LastError);
            Require(preview!=null,"Require confirmation before removing the selected mark");
            if(slide) Require(Children(preview).OfType<TextBox>().Single().Text=="مهندس",
                "Preview only the selected word without its damma");
            ((Button)preview.Controls.Find(confirm ? "confirm" : "cancel",true).Single()).PerformClick();
        }
        return await edited;
    }

    static async Task CheckArabicCell(Shell shell,string evidence,string fixtures)
    {
        string source=Path.GetFullPath(Path.Combine(fixtures,"..","..","..","docs","relay","evidence",
            "r09","linux-calc-arabic","marked.xlsx"));
        byte[] original=File.ReadAllBytes(source);
        Require(await shell.OpenDocument(source),"Open mixed Arabic text and a formula");
        var tab=shell.Current;
        await shell.FocusTab(tab);
        Key(Keys.Home,true);
        await WaitForCalcCell(tab,0,0);
        Require(!await EditArabicObjectText(shell,"clear",null,false),"Cancel cell diacritic removal");
        Require(await EditArabicObjectText(shell,"clear",null,true),"Remove only the selected cell mark");
        Require(await shell.ArabicEdit("undo",null),"Undo cell text removal");
        Require(await shell.ArabicEdit("redo",null),"Redo cell text removal");
        Require(await EditArabicObjectText(shell,"insert","َ",true),"Insert fatha at the chosen cell caret");
        string saved=Path.Combine(evidence,"arabic-cell.xlsx");
        Require(await shell.SaveDocument(tab,saved),"Publish edited Arabic cell text");
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"Keep the original Arabic workbook intact");
        await CloseTemplate(shell,tab,"Close edited Arabic workbook");
        Require(await shell.OpenDocument(saved),"Reopen edited Arabic workbook");
        var strings=Part(saved,"xl/sharedStrings.xml").Root.Elements().ToArray();
        var cells=Part(saved,"xl/worksheets/sheet1.xml").Descendants().Where(x=>x.Name.LocalName=="c")
            .ToDictionary(x=>(string)x.Attribute("r"));
        var value=strings[(int)cells["A1"].Elements().Single(x=>x.Name.LocalName=="v")];
        Require(value.Value=="A🟦 مَهندس ۖ سَ" && value.Descendants().Any(x=>x.Name.LocalName=="color" &&
            ((string)x.Attribute("rgb") ?? "").EndsWith("157030",StringComparison.OrdinalIgnoreCase)),
            "Original alphabet, neighboring marks, emoji and formatted run survive reopen");
        Require(cells["B1"].Elements().Any(x=>x.Name.LocalName=="f" && x.Value=="1+2"),"Retain adjacent formula");
        var reopened=shell.Current;
        await shell.FocusTab(reopened);
        await Wait(()=>NativeKeyboard.EditorFocused(reopened),"Focus reopened workbook before formula selection");
        await SelectCalcCell(reopened,1,0);
        Require(!await shell.ArabicEdit("insert","َ") && !reopened.Dirty,"Formula cell rejects text insertion");
        await Wait(()=>NativeKeyboard.EditorFocused(reopened),"Restore focus after formula cell rejection");
        await CloseTemplate(shell,reopened,"Close reopened Arabic workbook");

        string locked=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets","locked-arabic.xlsx"));
        byte[] lockedBytes=File.ReadAllBytes(locked);
        Require(await shell.OpenDocument(locked),"Open protected Arabic worksheet");
        var protectedTab=shell.Current;
        await WaitForCalcCell(protectedTab,0,0);
        Require(!await shell.ArabicEdit("clear",null) && !protectedTab.Dirty,"Locked text rejects diacritic removal");
        await CloseTemplate(shell,protectedTab,"Close protected Arabic worksheet");
        Require(lockedBytes.SequenceEqual(File.ReadAllBytes(locked)),"Protected Arabic text fixture stays intact");
    }

    static async Task SelectCalcCell(DocumentTab tab,int column,int row,bool rightToLeft=false)
    {
        // The unfrozen fixtures use the first three rows and columns. Stay in
        // the grid because Return from the name box moved one row past B2 in
        // both packaged Windows tests. Check the full range after every key.
        Require(NativeKeyboard.EditorFocused(tab),"The embedded Calc window owns keyboard focus");
        Key(Keys.Home,true);
        await WaitForCalcCell(tab,0,0);
        for(int currentRow=1;currentRow<=row;currentRow++) {
            Key(Keys.Down);
            await WaitForCalcCell(tab,0,currentRow);
        }
        Keys nextColumn=rightToLeft ? Keys.Left : Keys.Right;
        for(int currentColumn=1;currentColumn<=column;currentColumn++) {
            Key(nextColumn);
            await WaitForCalcCell(tab,currentColumn,row);
        }
    }

    static async Task SelectThreeRowTable(DocumentTab tab)
    {
        Key(Keys.Home,true);
        await WaitForCalcCell(tab,0,0);
        Key(Keys.Right,false,true);
        await WaitForCalcCell(tab,0,0,1,0);
        Key(Keys.Down,false,true);
        await WaitForCalcCell(tab,0,0,1,1);
        Key(Keys.Down,false,true);
        await WaitForCalcCell(tab,0,0,1,2);
    }

    static async Task CheckSortFilterDirection(Shell shell,string evidence)
    {
        string original=Path.Combine(evidence,"sort-source.csv");
        const string rows="ID,الاسم\r\n002,ثانٍ\r\n001,أوّل\r\n";
        File.WriteAllText(original,rows,new System.Text.UTF8Encoding(false));
        Require(await shell.OpenDocument(original),"Open Arabic sort fixture " + shell.LastError);
        var tab=shell.Current;
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus Arabic sort fixture");
        await SelectThreeRowTable(tab);
        await ClickCalcCommand(shell,tab,"autofilter");
        await SelectCalcCell(tab,0,1);
        await ClickCalcCommand(shell,tab,"sort_ascending");
        await ClickCalcCommand(shell,tab,"sheet_rtl",true);
        string saved=Path.Combine(evidence,"sorted-rtl.xlsx");
        Require(await shell.SaveDocument(tab,saved),"Save filtered RTL workbook " + shell.LastError);
        var sheet=Part(saved,"xl/worksheets/sheet1.xml");
        Require(sheet.Descendants().Any(x=>x.Name.LocalName=="sheetView" && (bool?)x.Attribute("rightToLeft")==true),
            "Saved worksheet uses right-to-left layout");
        Require(sheet.Descendants().Any(x=>x.Name.LocalName=="autoFilter" && (string)x.Attribute("ref")=="A1:B3"),
            "Saved filter covers the header and both records");
        await CloseTemplate(shell,tab,"Close sorted workbook");
        Require(await shell.OpenDocument(saved),"Reopen sorted RTL workbook");
        string csv=Path.Combine(evidence,"sorted.csv");
        Require(await shell.ExportDocument(shell.Current,csv),"Export reopened sorted worksheet");
        Require(File.ReadAllText(csv)=="ID,الاسم\r\n001,أوّل\r\n002,ثانٍ\r\n",
            "Ascending order preserves leading zeros, Arabic marks and record pairing");
        Require(File.ReadAllText(original)==rows,"Original sorting fixture preserved");
        await CloseTemplate(shell,shell.Current,"Close reopened sorted workbook");
    }

    static void CheckCreatedXlsx(string output)
    {
        var chart=Part(output,"xl/charts/chart1.xml");
        var series=chart.Descendants().Single(x=>x.Name.LocalName=="ser");
        Require(chart.Descendants().Any(x=>x.Name.LocalName=="barDir" && (string)x.Attribute("val")=="col") &&
            series.Descendants().Any(x=>x.Name.LocalName=="f" && x.Value.EndsWith("!$B$2:$B$3")) &&
            series.Descendants().Any(x=>x.Name.LocalName=="f" && x.Value.EndsWith("!$A$2:$A$3")),
            "Created column chart retains selection values and categories");
        var pivot=Part(output,"xl/pivotTables/pivotTable1.xml");
        Require(pivot.Descendants().Any(x=>x.Name.LocalName=="dataField" &&
            ((string)x.Attribute("subtotal") ?? "sum")=="sum"),"Created pivot uses SUM");
        var summary=Part(output,"xl/worksheets/sheet2.xml");
        Require(summary.Descendants().Any(x=>x.Name.LocalName=="v" && x.Value=="13" &&
            (string)x.Parent.Attribute("t")!="s"),"Pivot summary contains the budget total");
    }

    static async Task CheckChartPivotCreation(Shell shell,string evidence,string fixtures)
    {
        bool initialArabic=WorkspaceSettings.Read("Language","en")=="ar";
        foreach(bool arabic in new[] {false,true}) {
            if((WorkspaceSettings.Read("Language","en")=="ar")!=arabic)
                await SetSheetTestLanguage(shell,arabic);
            string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets",arabic ? "budget.ots" : "budget.xltx"));
            byte[] original=File.ReadAllBytes(source);
            Require(await shell.OpenDocument(source),"Open chart source template " + shell.LastError);
            var tab=shell.Current;
            var locale=await tab.Editor.Call(new {cmd="ui_locale",tab=tab.Id});
            Require((string)locale["locale"]==(arabic ? "ar" : "en-US"),"Calc UI locale " + locale["locale"]);
            CheckPublisherFooter(shell,arabic);
            await shell.FocusTab(tab);
            await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus chart source worksheet");
            await SelectThreeRowTable(tab);
            var menu=(ToolStripDropDownButton)Item(shell,arabic ? "أدوات الورقة" : "Sheet tools");
            menu.ShowDropDown();
            var chart=(ToolStripMenuItem)menu.DropDownItems.Find("column_chart",false).Single();
            await Wait(()=>chart.Enabled,"Enable chart for selected A1:B3");
            Require(menu.DropDown.RightToLeft==(arabic ? RightToLeft.Yes : RightToLeft.No) &&
                chart.AccessibleName==(arabic ? "إدراج مخطط أعمدة من التحديد" : "Insert column chart from selection"),
                "Localized chart control and menu direction");
            Capture(shell,evidence,arabic ? "sheet-tools-ar" : "sheet-tools-en");
            chart.PerformClick();
            menu.HideDropDown();
            await Wait(()=>!tab.Busy,"Create selected column chart");
            await shell.FocusTab(tab);
            await Wait(()=>NativeKeyboard.EditorFocused(tab),"Restore focus before pivot");
            await SelectThreeRowTable(tab);
            await ClickCalcCommand(shell,tab,"sum_pivot");
            string output=Path.Combine(evidence,arabic ? "created-chart-pivot.ods" : "created-chart-pivot.xlsx");
            Require(await shell.SaveDocument(tab,output),"Save chart and pivot " + shell.LastError);
            if(!arabic) CheckCreatedXlsx(output);
            await CloseTemplate(shell,tab,"Close workbook with newly created chart and pivot");
            Require(await shell.OpenDocument(output),"Reopen chart and pivot workbook");
            await CloseTemplate(shell,shell.Current,"Close reopened chart and pivot workbook");
            Require(original.SequenceEqual(File.ReadAllBytes(source)),"Chart creation preserves the template");
        }
        if(!initialArabic) await SetSheetTestLanguage(shell,false);
    }

    static async Task SetSheetTestLanguage(Shell shell,bool arabic)
    {
        var dialog=await OpenSettings(shell);
        ((CheckBox)dialog.Controls.Find("language",true).Single()).Checked=arabic;
        ((Button)dialog.Controls.Find("apply",true).Single()).PerformClick();
        await Wait(()=>Application.OpenForms["WorkspaceSettings"]==null,"Apply spreadsheet UI language");

    }

    static async Task CheckFeatureWorkbook(Shell shell,string evidence,string fixtures)
    {
        string source=Path.GetFullPath(Path.Combine(fixtures,"..","..","..","docs","relay","evidence",
            "r09","linux-calc-baseline","feature-input.xlsx"));
        byte[] original=File.ReadAllBytes(source);
        Require(await shell.OpenDocument(source),"Open the Arabic chart and filter workbook " + shell.LastError);
        var tab=shell.Current;
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus the feature workbook");
        // In this workbook the active pane begins at B2. Ctrl+Home selects its first cell.
        Key(Keys.Home,true);
        await WaitForCalcCell(tab,1,1);
        await NativeKeyboard.TypeText("10",35);
        Key(Keys.Enter);
        await Wait(()=>tab.Dirty,"Change chart source cell B2");
        string copy=Path.Combine(evidence,"edited-features.xlsx");
        Require(await shell.SaveDocument(tab,copy),"Save workbook with updated chart data " + shell.LastError);
        var cells=Part(copy,"xl/worksheets/sheet1.xml").Descendants().Where(x=>x.Name.LocalName=="c")
            .ToDictionary(x=>(string)x.Attribute("r"));
        Require(cells["B2"].Elements().Any(x=>x.Name.LocalName=="v" && (double)x==10) &&
            cells["B4"].Elements().Any(x=>x.Name.LocalName=="f" && x.Value=="SUM(B2:B3)") &&
            cells["B4"].Elements().Any(x=>x.Name.LocalName=="v" && (double)x==16),
            "Native edit reached B2 and recalculated B4 before packaging");
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"Preserve original feature workbook bytes");
        var state=await tab.Editor.Call(new {cmd="dirty",tab=tab.Id});
        Require(!(bool)state["dirty"],"Published chart workbook closes without a save prompt");
        await CloseTemplate(shell,tab,"Close edited feature workbook");
        Require(await shell.OpenDocument(copy),"Reopen edited feature workbook " + shell.LastError);
        Capture(shell,evidence,"reopened-features");
        await CloseTemplate(shell,shell.Current,"Close reopened feature workbook");
    }

    static async Task CheckActiveBinaryFilter(Shell shell,string evidence,string fixtures)
    {
        string source=Path.GetFullPath(Path.Combine(fixtures,"..","..","..","docs","relay","evidence","r09","active-filter","input.xls"));
        byte[] original=File.ReadAllBytes(source);
        Require(await shell.OpenDocument(source),"Open filtered Arabic XLS " + shell.LastError);
        var tab=shell.Current;
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus filtered worksheet");
        await SelectCalcCell(tab,2,1,rightToLeft:true);
        await NativeKeyboard.TypeText("20",35);
        Key(Keys.Enter);
        await Wait(()=>tab.Dirty,"Edit visible filtered record");
        string target=Path.Combine(evidence,"active-filter.xls");
        Require(await shell.SaveDocument(tab,target),"Save filtered XLS " + shell.LastError);
        await CloseTemplate(shell,tab,"Close filtered XLS");
        Require(await shell.OpenDocument(target),"Reopen filtered XLS");
        string rich=Path.Combine(evidence,"reopened-active-filter.xlsx");
        Require(await shell.SaveDocument(shell.Current,rich,"save_copy"),"Inspect reopened filter " + shell.LastError);
        XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var sheet=Part(rich,"xl/worksheets/sheet1.xml");
        var filter=sheet.Descendants(ns+"autoFilter").Single();
        var column=filter.Element(ns+"filterColumn");
        Require((string)filter.Attribute("ref")=="A1:C4" && (int)column.Attribute("colId")==1 &&
            (string)column.Descendants(ns+"filter").Single().Attribute("val")=="القاهرة","Arabic filter criterion survives");
        var rows=sheet.Descendants(ns+"row").ToDictionary(x=>(int)x.Attribute("r"));
        Require((bool?)rows[3].Attribute("hidden")==true &&
            new[]{1,2,4}.All(i=>(bool?)rows[i].Attribute("hidden")!=true),"Only the excluded record stays hidden");
        var values=sheet.Descendants(ns+"c").ToDictionary(x=>(string)x.Attribute("r"));
        Require((double)values["C2"].Element(ns+"v")==20 && (double)values["C3"].Element(ns+"v")==11 &&
            (double)values["C4"].Element(ns+"v")==15,"Retain edited, hidden and following amounts");
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"Keep source filter workbook intact");
        await CloseTemplate(shell,shell.Current,"Close reopened active filter");
    }

    static async Task CheckBinarySheet(Shell shell,string evidence,string fixtures)
    {
        await CheckActiveBinaryFilter(shell,evidence,fixtures);
        string path=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets","budget.xls"));
        byte[] original=File.ReadAllBytes(path);
        Require(await shell.OpenDocument(path),"Open BIFF8 budget " + shell.LastError);
        var tab=shell.Current;
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus native XLS grid");
        await SelectCalcCell(tab,1,1);
        await NativeKeyboard.TypeText("10",35);
        Key(Keys.Enter);
        await Wait(()=>tab.Dirty,"Edit native XLS budget");
        string copy=Path.Combine(evidence,"edited-budget.xls");
        Require(await shell.SaveDocument(tab,copy),"Publish BIFF8 budget " + shell.LastError);
        Require(original.SequenceEqual(File.ReadAllBytes(path)),"Original XLS bytes preserved");
        await CloseTemplate(shell,tab,"Close edited XLS");
        Require(await shell.OpenDocument(copy),"Reopen edited XLS " + shell.LastError);
        string rich=Path.Combine(evidence,"reopened-xls.xlsx");
        Require(await shell.SaveDocument(shell.Current,rich,"save_copy"),"Read reopened XLS through rich workbook copy");
        var cell=Part(rich,"xl/worksheets/sheet1.xml").Descendants().Single(x=>x.Name.LocalName=="c" && (string)x.Attribute("r")=="B4");
        Require(cell.Elements().Any(x=>x.Name.LocalName=="f" && x.Value=="SUM(B2:B3)") &&
            cell.Elements().Any(x=>x.Name.LocalName=="v" && x.Value=="16"),"BIFF8 formula and recalculated result survived reopen");
        Require(await shell.ExportDocument(shell.Current,Path.Combine(evidence,"edited-xls.pdf")),"Live XLS PDF export");
        await CloseTemplate(shell,shell.Current,"Close reopened XLS budget");

        path=Path.Combine(Path.GetDirectoryName(path),"calculations.xls");
        original=File.ReadAllBytes(path);
        Require(await shell.OpenDocument(path),"Open RTL workbook with shared BIFF8 formulas");
        tab=shell.Current;
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus shared formula inputs");
        await SelectCalcCell(tab,1,1,rightToLeft:true);
        await NativeKeyboard.TypeText("10",35);
        Key(Keys.Enter);
        await Wait(()=>tab.Dirty,"Change price used by shared ROUND formula");
        copy=Path.Combine(evidence,"shared-formulas.xls");
        Require(await shell.SaveDocument(tab,copy),"Publish shared formulas in BIFF8 " + shell.LastError);
        Require(original.SequenceEqual(File.ReadAllBytes(path)),"Original BIFF8 formulas preserved");
        await CloseTemplate(shell,tab,"Close shared formula workbook");
        Require(await shell.OpenDocument(copy),"Reopen BIFF8 shared formulas");
        rich=Path.Combine(evidence,"shared-formulas.xlsx");
        Require(await shell.SaveDocument(shell.Current,rich,"save_copy"),"Inspect the reopened shared formulas");
        var worksheet=Part(rich,"xl/worksheets/sheet1.xml");
        var cells=worksheet.Descendants().Where(x=>x.Name.LocalName=="c").ToDictionary(x=>(string)x.Attribute("r"));
        string[] formulas={"ROUND(A2*B2,2)","ROUND(A3*B3,2)","SUM(C2:C3)","AVERAGE(C2:C3)","COUNT(C2:C3)",
            "MIN(C2:C3)","MAX(C2:C3)"};
        double[] values={30,16,46,23,2,16,30};
        for(int i=0;i<formulas.Length;i++) {
            var current=cells["C"+(i+2)];
            Require(current.Elements().Any(x=>x.Name.LocalName=="f" && x.Value==formulas[i]) &&
                current.Elements().Any(x=>x.Name.LocalName=="v" && (double)x==values[i]),
                "Reopened BIFF8 calculation " + formulas[i]);
        }
        Require(worksheet.Descendants().Any(x=>x.Name.LocalName=="sheetView" && (bool?)x.Attribute("rightToLeft")==true),
            "Reopened BIFF8 retained the RTL sheet");
        await CloseTemplate(shell,shell.Current,"Close reopened shared formulas");

        path=Path.GetFullPath(Path.Combine(fixtures,"..","..","..","docs","relay","evidence",
            "r09","linux-xls-conditional","input.xls"));
        original=File.ReadAllBytes(path);
        Require(await shell.OpenDocument(path),"Open conditional BIFF8 worksheet");
        tab=shell.Current;
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus BIFF8 conditional worksheet");
        await SelectCalcCell(tab,1,2);
        await NativeKeyboard.TypeText("12",35);
        Key(Keys.Enter);
        await Wait(()=>tab.Dirty,"Edit value across conditional formatting threshold");
        copy=Path.Combine(evidence,"conditional.xls");
        Require(await shell.SaveDocument(tab,copy),"Publish conditional XLS " + shell.LastError);
        await CloseTemplate(shell,tab,"Close conditional workbook");
        Require(await shell.OpenDocument(copy),"Reopen conditional workbook");
        rich=Path.Combine(evidence,"conditional.xlsx");
        Require(await shell.SaveDocument(shell.Current,rich,"save_copy"),"Inspect conditional XLS rich copy");
        var conditionSheet=Part(rich,"xl/worksheets/sheet1.xml");
        var condition=conditionSheet.Descendants().Single(x=>x.Name.LocalName=="conditionalFormatting");
        var rule=condition.Elements().Single();
        Require((string)condition.Attribute("sqref")=="B2:B3" && (string)rule.Attribute("operator")=="greaterThan" &&
            rule.Elements().Single(x=>x.Name.LocalName=="formula").Value=="6" &&
            conditionSheet.Descendants().Single(x=>x.Name.LocalName=="c" && (string)x.Attribute("r")=="B3")
            .Elements().Any(x=>x.Name.LocalName=="v" && x.Value=="12"),"Conditional rule and edited value survive BIFF8 reopen");
        Require(original.SequenceEqual(File.ReadAllBytes(path)),"Conditional editing preserves original BIFF8 bytes");
        await CloseTemplate(shell,shell.Current,"Close reopened conditional workbook");

        foreach(string kind in new[]{"filter","internal"}) {
            path=Path.GetFullPath(Path.Combine(fixtures,"..","..","..","docs","relay","evidence",
                "r09","linux-xls-"+kind,"input.xls"));
            original=File.ReadAllBytes(path);
            Require(await shell.OpenDocument(path),"Open binary worksheet " + kind);
            tab=shell.Current;
            await shell.FocusTab(tab);
            await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus binary worksheet " + kind);
            bool filter=kind=="filter";
            await SelectCalcCell(tab,filter ? 1 : 0,filter ? 2 : 0);
            await NativeKeyboard.TypeText(filter ? "Updated" : "12",35);
            Key(Keys.Enter);
            await Wait(()=>tab.Dirty,"Edit binary worksheet " + kind);
            copy=Path.Combine(evidence,kind+"-edit.xls");
            Require(await shell.SaveDocument(tab,copy),"Save binary worksheet " + kind + " " + shell.LastError);
            await CloseTemplate(shell,tab,"Close saved binary worksheet " + kind);
            Require(await shell.OpenDocument(copy),"Reopen binary worksheet " + kind);
            rich=Path.Combine(evidence,kind+"-reopened.xlsx");
            Require(await shell.SaveDocument(shell.Current,rich,"save_copy"),"Inspect binary worksheet " + kind);
            if(kind=="filter") {
                var filtered=Part(rich,"xl/worksheets/sheet1.xml");
                Require(filtered.Descendants().Any(x=>x.Name.LocalName=="autoFilter" && (string)x.Attribute("ref")=="A1:B3"),
                    "Binary filter range survives reopen");
                var strings=Part(rich,"xl/sharedStrings.xml").Root.Elements().ToArray();
                var edited=filtered.Descendants().Single(x=>x.Name.LocalName=="c" && (string)x.Attribute("r")=="B3");
                Require(strings[(int)edited.Elements().Single(x=>x.Name.LocalName=="v")].Value=="Updated",
                    "Edit survives under reopened filter header");
            } else {
                var summary=Part(rich,"xl/worksheets/sheet2.xml");
                foreach(var expected in new[]{new[]{"A1","22"},new[]{"A2","24"}}) {
                    var item=summary.Descendants().Single(x=>x.Name.LocalName=="c" && (string)x.Attribute("r")==expected[0]);
                    Require(item.Elements().Any(x=>x.Name.LocalName=="f" && x.Value.Contains("بيانات")) &&
                        item.Elements().Any(x=>x.Name.LocalName=="v" && x.Value==expected[1]),
                        "Cross-sheet BIFF8 formula and calculated value " + expected[0]);
                }
            }
            await CloseTemplate(shell,shell.Current,"Close reopened binary worksheet " + kind);
            Require(original.SequenceEqual(File.ReadAllBytes(path)),"Keep binary worksheet source " + kind);
        }

        path=Path.GetFullPath(Path.Combine(fixtures,"..","..","..","docs","relay","evidence",
            "r09","linux-calc-controls","same.xls"));
        original=File.ReadAllBytes(path);
        Require(await shell.OpenDocument(path),"Open binary chart, filter and conditional rules");
        tab=shell.Current;
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus binary chart worksheet");
        await SelectCalcCell(tab,1,1);
        await NativeKeyboard.TypeText("10",35);
        Key(Keys.Enter);
        await Wait(()=>tab.Dirty,"Edit binary chart data");
        copy=Path.Combine(evidence,"edited-chart.xls");
        Require(await shell.SaveDocument(tab,copy),"Save binary chart " + shell.LastError);
        await CloseTemplate(shell,tab,"Close edited binary chart");
        Require(await shell.OpenDocument(copy),"Reopen same-format chart");
        rich=Path.Combine(evidence,"reopened-chart.xlsx");
        Require(await shell.SaveDocument(shell.Current,rich,"save_copy"),"Inspect reopened binary chart");
        var bar=Part(rich,"xl/charts/chart1.xml");
        var series=bar.Descendants().Single(x=>x.Name.LocalName=="ser");
        Require(series.Descendants().Any(x=>x.Name.LocalName=="f" && x.Value.EndsWith("!$B$2:$B$3")) &&
            series.Descendants().Any(x=>x.Name.LocalName=="numCache" && x.Descendants().Any(v=>v.Name.LocalName=="v" && v.Value=="10")),
            "Reopened BIFF8 chart retains series range and updated cache");
        Require(original.SequenceEqual(File.ReadAllBytes(path)),"Editing BIFF8 chart preserves original bytes");
        await CloseTemplate(shell,shell.Current,"Close reopened binary chart");

        path=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets","frozen.xls"));
        original=File.ReadAllBytes(path);
        Require(await shell.OpenDocument(path),"Open frozen RTL BIFF8 worksheet");
        copy=Path.Combine(evidence,"frozen.xls");
        Require(await shell.SaveDocument(shell.Current,copy),"Save frozen BIFF8 copy");
        await CloseTemplate(shell,shell.Current,"Close frozen BIFF8 workbook");
        Require(await shell.OpenDocument(copy),"Reopen frozen BIFF8 copy");
        rich=Path.Combine(evidence,"frozen-from-xls.xlsx");
        Require(await shell.SaveDocument(shell.Current,rich,"save_copy"),"Publish rich copy of frozen BIFF8");
        var pane=Part(rich,"xl/worksheets/sheet1.xml").Descendants().Single(x=>x.Name.LocalName=="pane");
        Require((string)pane.Attribute("state")=="frozen" && (double?)pane.Attribute("xSplit")==1 &&
            (double?)pane.Attribute("ySplit")==1 && (string)pane.Attribute("topLeftCell")=="B2",
            "Freeze row and column survive BIFF8 reopen and rich XLSX copy");
        Require(original.SequenceEqual(File.ReadAllBytes(path)),"Original frozen BIFF8 workbook preserved");
        await CloseTemplate(shell,shell.Current,"Close frozen BIFF8 copy");

    }

    static async Task CheckDelimitedSheets(Shell shell,string evidence,string fixtures)
    {
        foreach(string ext in new[]{"csv","tsv"}) {
            string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets","literal."+ext));
            byte[] original=File.ReadAllBytes(source);
            Require(await shell.OpenDocument(source),"Open literal UTF-8 " + ext + " " + shell.LastError);
            var tab=shell.Current;
            Require(tab.Extension==".xlsx" && !tab.ReadOnly && !tab.HasSaveTarget,"Editable private workbook for "+ext);
            await shell.FocusTab(tab);
            await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus imported " + ext);
            Key(Keys.Home,true);
            await NativeKeyboard.TypeText("Edited",35);
            Key(Keys.Enter);
            await Wait(()=>tab.Dirty,"Change the imported column header");
            string copy=Path.Combine(evidence,"edited-literal."+ext);
            // A recovery checkpoint holds the tab busy; export must wait for it, not be ignored.
            var checkpoint=shell.CheckpointEdits();
            Require(await shell.ExportDocument(tab,copy),"Export current sheet as " + ext + " " + shell.LastError);
            await checkpoint;
            Require(tab.Dirty && original.SequenceEqual(File.ReadAllBytes(source)),"Delimited export preserves dirty state and source");
            string expected=File.ReadAllText(source).Replace("\r\n","\n");
            Require(expected.StartsWith("Code",StringComparison.Ordinal) &&
                File.ReadAllText(copy).Replace("\r\n","\n")=="Edited"+expected.Substring(4),
                "Displayed fields retain the fixture's ragged rows and trailing empty records");
            string rich=Path.Combine(evidence,"literal-"+ext+".xlsx");
            Require(await shell.SaveDocument(tab,rich),"Save rich workbook after delimited export");
            var cells=Part(rich,"xl/worksheets/sheet1.xml").Descendants().Where(x=>x.Name.LocalName=="c");
            var text=cells.Single(x=>(string)x.Attribute("r")=="C2");
            Require(!text.Elements().Any(x=>x.Name.LocalName=="f") && (string)text.Attribute("t")=="s",
                "Formula-shaped input remains literal spreadsheet text");
            await CloseTemplate(shell,tab,"Close imported " + ext);
            Require(await shell.OpenDocument(copy),"Reopen edited " + ext);
            await CloseTemplate(shell,shell.Current,"Close reopened " + ext);
        }
    }

    static async Task CheckOpenDocumentSheet(Shell shell,string evidence,string fixtures)
    {
        string path=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets","budget.ots"));
        byte[] original=File.ReadAllBytes(path);
        Require(await shell.OpenDocument(path),"Open protected OTS budget " + shell.LastError);
        var tab=shell.Current;
        Require(tab.Extension==".ods" && !tab.HasSaveTarget && !tab.ReadOnly &&
            Shell.IsChild(tab.Surface.Handle,tab.Child),"New ODS from native template");
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus native ODS grid");
        await SelectCalcCell(tab,1,1);
        await NativeKeyboard.TypeText("10",35);
        Key(Keys.Enter);
        await Wait(()=>tab.Dirty,"Edit native ODS budget amount");
        string copy=Path.Combine(evidence,"edited-budget.ods");
        Require(await shell.SaveDocument(tab,copy),"Save ODS budget " + shell.LastError);
        XNamespace table="urn:oasis:names:tc:opendocument:xmlns:table:1.0";
        XNamespace office="urn:oasis:names:tc:opendocument:xmlns:office:1.0";
        var sheet=Part(copy,"content.xml").Descendants(table+"table").Single();
        var total=sheet.Descendants(table+"table-cell").Single(x=>(string)x.Attribute(table+"formula")=="of:=SUM([.B2:.B3])");
        Require((string)sheet.Attribute(table+"name")=="ميزانية" && (string)total.Attribute(office+"value")=="16",
            "Saved ODS retained the sheet, formula and recalculated total");
        Require(original.SequenceEqual(File.ReadAllBytes(path)),"OTS source bytes preserved");
        await CloseTemplate(shell,tab,"Close edited ODS");
        Require(await shell.OpenDocument(copy),"Reopen edited ODS " + shell.LastError);
        string pdf=Path.Combine(evidence,"edited-budget.pdf");
        Require(await shell.ExportDocument(shell.Current,pdf),"Export reopened ODS to PDF " + shell.LastError);
        Capture(shell,evidence,"reopened-ods");
        await CloseTemplate(shell,shell.Current,"Close reopened ODS budget");
    }

    static async Task CheckPivotCaption(Shell shell,string evidence,string fixtures)
    {
        string path=Path.GetFullPath(Path.Combine(fixtures,"..","windows-sheets","region-totals.xlsx"));
        byte[] original=File.ReadAllBytes(path);
        Require(await shell.OpenDocument(path),"Open worksheet-backed pivot " + shell.LastError);
        string copy=Path.Combine(evidence,"region-totals.xlsx");
        var tab=shell.Current;
        Require(await shell.SaveDocument(tab,copy),"Publish pivot workbook " + shell.LastError);
        const string caption="إجمالي المبيعات";
        var pivot=Part(copy,"xl/pivotTables/pivotTable1.xml").Root;
        Require((string)pivot.Attribute("grandTotalCaption")==caption,"Saved pivot definition retains Arabic grand-total caption");
        var cells=Part(copy,"xl/worksheets/sheet2.xml").Descendants().Where(x=>x.Name.LocalName=="c")
            .ToDictionary(x=>(string)x.Attribute("r"));
        var strings=Part(copy,"xl/sharedStrings.xml").Root.Elements().ToArray();
        var label=cells["A4"];
        var index=(int)label.Elements().Single(x=>x.Name.LocalName=="v");
        Require((string)label.Attribute("t")=="s" && strings[index].Value==caption &&
            cells["B4"].Elements().Any(x=>x.Name.LocalName=="v" && x.Value=="16"),
            "Native sheet retains Arabic grand-total label and numeric total");
        Require(original.SequenceEqual(File.ReadAllBytes(path)),"Source pivot workbook unchanged");
        await CloseTemplate(shell,tab,"Close pivot workbook");
        Require(await shell.OpenDocument(copy),"Reopen captioned pivot " + shell.LastError);
        tab=shell.Current;
        string refreshed=Path.Combine(evidence,"refreshed-pivot.xlsx");
        Require(await shell.SaveDocument(tab,refreshed),"Save As from the protected pivot workbook " + shell.LastError);
        byte[] beforeRefresh=File.ReadAllBytes(refreshed);
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus pivot source workbook");
        await SelectCalcCell(tab,1,1);
        await WaitForCalcCell(tab,1,1,sheet:"Sales");
        await NativeKeyboard.TypeText("12",35);
        Key(Keys.Enter);
        await WaitForCalcCell(tab,1,2,sheet:"Sales");
        Key(Keys.PageDown,true);
        await WaitForCalcCell(tab,0,0,sheet:"Summary");
        await ClickCalcCommand(shell,tab,"refresh_pivot");
        await Wait(()=>tab.Dirty,"Refreshed workbook has unsaved changes");
        string savedCopy=Path.Combine(evidence,"refreshed-pivot-copy.xlsx");
        Require(await shell.SaveDocument(tab,savedCopy,"save_copy"),"Save a Copy of the live pivot " + shell.LastError);
        Require(tab.FilePath==refreshed && tab.Dirty && beforeRefresh.SequenceEqual(File.ReadAllBytes(refreshed)),
            "Save a Copy keeps the active document, pending edits and published version");
        await shell.Command("save");
        await Wait(()=>!tab.Dirty || shell.LastError!=null,"Save to the published pivot workbook");
        Require(shell.LastError==null,"Update the published pivot " + shell.LastError);
        string previous=Directory.GetFiles(evidence,"refreshed-pivot.previous-*.xlsx").Single();
        Require(beforeRefresh.SequenceEqual(File.ReadAllBytes(previous)) && original.SequenceEqual(File.ReadAllBytes(path)),
            "Save preserves the exact previous version and original input");
        foreach(string output in new[]{refreshed,savedCopy}) {
            var totals=Part(output,"xl/worksheets/sheet2.xml");
            var total=totals.Descendants().Single(x=>x.Name.LocalName=="c" && (string)x.Attribute("r")=="B4");
            Require(total.Elements().Any(x=>x.Name.LocalName=="v" && x.Value=="21") &&
                (string)Part(output,"xl/pivotTables/pivotTable1.xml").Root.Attribute("grandTotalCaption")==caption,
                "Refreshed pivot retains the new total and Arabic caption in " + Path.GetFileName(output));
        }
        await CloseTemplate(shell,tab,"Close refreshed pivot workbook");
        Require(await shell.OpenDocument(refreshed),"Reopen refreshed pivot workbook");
        await CloseTemplate(shell,shell.Current,"Close reopened refreshed pivot workbook");
    }

    static async Task CheckPresentationFormats(Shell shell,string evidence,string fixtures)
    {
        foreach(string extension in new[]{".odp",".otp",".potx"}) {
            string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-slides","impress"+extension));
            byte[] original=File.ReadAllBytes(source);
            Require(await shell.OpenDocument(source),"Open embedded presentation " + extension + " " + shell.LastError);
            var tab=shell.Current;
            string expected=extension==".potx" ? ".pptx" : ".odp";
            Require(tab.Extension==expected && !tab.HasSaveTarget && !tab.ReadOnly &&
                Shell.IsChild(tab.Surface.Handle,tab.Child),"Open a private editable presentation " + extension);
            string stem="presentation-" + extension.Substring(1);
            string copy=Path.Combine(evidence,stem+expected);
            Require(await shell.SaveDocument(tab,copy),"Publish presentation copy " + extension + " " + shell.LastError);
            string part=expected==".pptx" ? "ppt/slides/slide1.xml" : "content.xml";
            Require(Part(copy,part).Root.Value.Contains("Original slide"),"Saved slide retains its text " + extension);
            await CloseTemplate(shell,tab,"Close saved presentation " + extension);
            Require(await shell.OpenDocument(copy),"Reopen presentation copy " + extension + " " + shell.LastError);
            Require(await shell.ExportDocument(shell.Current,Path.Combine(evidence,stem+".pdf")),
                "Export the reopened presentation " + extension + " " + shell.LastError);
            await CloseTemplate(shell,shell.Current,"Close reopened presentation " + extension);
            Require(original.SequenceEqual(File.ReadAllBytes(source)),"Preserve the source presentation " + extension);
        }
    }

    static async Task MixedCycles(Shell shell,string evidence,string fixtures,string odp,string ppt)
    {
        var pdf = Path.Combine(evidence, "mixed.pdf");
        string writer = Path.Combine(fixtures, "writer.docx");
        Require(await shell.OpenDocument(writer), "Open source for live PDF export");
        Require(await shell.ExportDocument(shell.Current, pdf), "Export mixed PDF");
        Require(await shell.CloseDocument(shell.Current), "Close PDF source");
        var textFile = Path.Combine(evidence, "mixed.txt");
        File.WriteAllText(textFile, "MoDocs العربية");
        var jpg = Path.Combine(evidence, "mixed.jpg");
        var jpeg = Path.Combine(evidence, "mixed.jpeg");
        using (var bitmap = new Bitmap(Path.Combine(fixtures, "original.png"))) bitmap.Save(jpg, System.Drawing.Imaging.ImageFormat.Jpeg);
        File.Copy(jpg, jpeg);
        var paths = new[] { writer, Path.Combine(fixtures,"calc.xlsx"), Path.Combine(fixtures,"impress.pptx"), textFile,
            pdf, Path.Combine(fixtures,"original.png"), jpg, jpeg, odp, ppt };
        using (var samples = new StreamWriter(Path.Combine(evidence, "mixed-timings.csv"))) {
            samples.WriteLine("cycle,format,open_ms,close_ms,shell_private_bytes,shell_cpu_ms");
            for (int cycle = 0; cycle < 100; cycle++) {
                string path = paths[cycle % paths.Length];
                var timer = Stopwatch.StartNew();
                Require(await shell.OpenDocument(path), "Open mixed cycle " + cycle + " " + shell.LastError);
                var tab = shell.Current;
                long open = timer.ElapsedMilliseconds;
                if (cycle == 4) {
                    Require(tab.PdfView != null && tab.Editor == null, "Dedicated PDF renderer");
                    Capture(shell, evidence, "pdf-render");
                }
                if (cycle == 5) {
                    Require(tab.ImageView != null && tab.Editor == null, "Dedicated image renderer");
                    Capture(shell, evidence, "image-view");
                }
                timer.Restart();
                Require(await shell.CloseDocument(tab) && tab.IsDisposed, "Close mixed cycle " + cycle + " " + shell.LastError);
                using (var process = Process.GetCurrentProcess()) samples.WriteLine("{0},{1},{2},{3},{4},{5}",cycle,
                    Path.GetExtension(path),open,timer.ElapsedMilliseconds,process.PrivateMemorySize64,(long)process.TotalProcessorTime.TotalMilliseconds);
                samples.Flush();
            }
        }
        Console.WriteLine("PASS 100 mixed open/close cycles");
    }

    static async Task Mixed(Shell shell, string evidence, string fixtures)
    {
        await CheckPresentationFormats(shell,evidence,fixtures);
        await CheckSlideStructure(shell,evidence,fixtures);
        await CheckLegacyPresentation(shell,evidence,fixtures);
        await CheckArabicSlide(shell,evidence,fixtures,".odp");
        await CheckArabicSlide(shell,evidence,fixtures,".pptx");
        await CheckCalcTemplate(shell,evidence,fixtures);
        await CheckPivotCaption(shell,evidence,fixtures);
        await CheckOpenDocumentSheet(shell,evidence,fixtures);
        await CheckDelimitedSheets(shell,evidence,fixtures);
        await CheckBinarySheet(shell,evidence,fixtures);
        await CheckFeatureWorkbook(shell,evidence,fixtures);
        await CheckChartPivotCreation(shell,evidence,fixtures);
        await CheckSortFilterDirection(shell,evidence);
        await CheckArabicCell(shell,evidence,fixtures);
        await CheckSheetFormatPrints(shell,evidence,fixtures);
        await CheckPrintLifecycle(shell,evidence,fixtures);
        await CheckNew(shell,evidence);
        await CheckImage(shell,evidence);
        await CheckBilingual(shell,evidence,fixtures);
        await CheckPdfEdits(shell,evidence,fixtures);
        await MixedCycles(shell,evidence,fixtures,Path.Combine(evidence,"slide-structure.odp"),
            Path.Combine(evidence,"legacy-edited.ppt"));
        string writer = Path.Combine(fixtures,"writer.docx");
        var opening = shell.OpenDocument(writer);
        var loading = shell.Current;
        Require(await shell.CloseDocument(loading) && !await opening && loading.IsDisposed, "Cancel while opening");
        Require(await shell.OpenDocument(writer), "Start isolated victim");
        var victim = shell.Current;
        Require(await shell.OpenDocument(Path.Combine(fixtures, "calc.xlsx")), "Start unaffected Calc tab");
        var survivor = shell.Current;
        victim.Editor.CancelLoading(); // Terminate only this synthetic document's controller.
        await Wait(() => victim.Editor.IsDisconnected, "Controller failure reported");
        var surviving = Path.Combine(evidence, "survivor.xlsx");
        Require(await shell.SaveDocument(survivor, surviving), "Other editor survives injected failure");
        bool confirmed=false;
        using (var timer = new Timer { Interval = 100 }) {
            timer.Tick += delegate {
                var dialog=Application.OpenForms["EditorStopped"];
                if(dialog==null || !dialog.Visible) return;
                timer.Stop();
                var confirm=dialog.Controls.Find("confirm",true).SingleOrDefault() as Button;
                var cancel=dialog.Controls.Find("cancel",true).SingleOrDefault() as Button;
                bool rtl=dialog.RightToLeft==RightToLeft.Yes;
                confirmed=confirm!=null && cancel!=null && dialog.RightToLeftLayout==rtl &&
                    dialog.AcceptButton==cancel && dialog.CancelButton==cancel &&
                    confirm.Text==WorkspaceText.Get("Close tab",rtl) && cancel.Text==WorkspaceText.Get("Cancel",rtl);
                Capture(dialog,evidence,"controller-loss-confirmation");
                if(confirmed) confirm.PerformClick();
                else dialog.DialogResult=DialogResult.Cancel;
            };
            timer.Start();
            Require(await shell.CloseDocument(victim) && confirmed,"Confirm the localized close after engine loss");
        }
        Require(await shell.CloseDocument(survivor), "Close unaffected editor");
        Require(await shell.OpenDocument(writer) && await shell.CloseDocument(shell.Current), "Reopen after crash");
        Console.WriteLine("PASS 100 mixed open/close cycles, cancellation and controller-loss isolation");
    }

    static async Task CheckSlideStructure(Shell shell,string evidence,string fixtures)
    {
        const string marker="Original slide";
        bool startArabic=WorkspaceSettings.Read("Language","en")=="ar";
        if(startArabic) await SetSheetTestLanguage(shell,false);
        foreach (var suffix in new[]{".pptx",".odp"}) {
            string source=suffix==".pptx" ? Path.Combine(fixtures,"impress.pptx") :
                Path.GetFullPath(Path.Combine(fixtures,"..","windows-slides","impress.odp"));
            byte[] original=File.ReadAllBytes(source);
            Require(await shell.OpenDocument(source),"Open the slide structure fixture " + suffix);
            var tab=shell.Current;
            var locale=await tab.Editor.Call(new {cmd="ui_locale",tab=tab.Id});
            Require((string)locale["locale"]=="en-US","English Impress editor locale");
            if(suffix==".pptx") {
                var menu=(ToolStripDropDownButton)Item(shell,"Slide tools");
                menu.ShowDropDown();
                var duplicate=(ToolStripMenuItem)menu.DropDownItems.Find("duplicate_slide",false).Single();
                await Wait(()=>duplicate.Enabled,"English slide menu queries native availability");
                Require(menu.DropDown.RightToLeft==RightToLeft.No && duplicate.AccessibleName=="Duplicate slide",
                    "English slide tools use LTR and accessible labels");
                Capture(shell,evidence,"slide-tools-en");
                menu.HideDropDown();
            }
            Func<Task<bool[]>> read=async delegate {
                var state=await tab.Editor.Call(new {cmd="slide_pages",tab=tab.Id});
                return ((System.Collections.IEnumerable)state["texts"]).Cast<string>()
                    .Select(text=>text.Contains(marker)).ToArray();
            };
            Require((await read()).SequenceEqual(new[]{true}),"Initial slide text");
            string[] steps={"insert_slide","move_slide_up","move_slide_down","delete_slide","duplicate_slide","undo","redo"};
            bool[][] expected={new[]{true,false},new[]{false,true},new[]{true,false},new[]{true},
                new[]{true,true},new[]{true},new[]{true,true}};
            for(int index=0;index<steps.Length;index++) {
                await ClickFormattingCommand(shell,tab,"slideFormatting",steps[index]);
                Require((await read()).SequenceEqual(expected[index]),"Native slide order after " + steps[index] + " " + suffix);
            }
            await ClickFormattingCommand(shell,tab,"slideFormatting","slide_notes");
            await ClickFormattingCommand(shell,tab,"slideFormatting","normal_slides");
            await CheckSlideNotes(shell,tab);
            await CheckSlideShow(shell,tab,evidence,"slide-show-edited-"+suffix.Substring(1));
            await CheckNativeNotes(tab,PresenterCue,"after Escape "+suffix);
            await ClickFormattingCommand(shell,tab,"slideFormatting","slide_title_layout");
            await AddOfficePicture(shell,tab,evidence,"slide-"+suffix.Substring(1),
                ()=>ClickFormattingCommand(shell,tab,"slideFormatting","slide_picture"));
            string recovered=await CapturePresentationRecovery(shell,tab,evidence,"slide-recovery"+suffix);
            if (suffix==".pptx") {
                foreach (var slide in new[]{"slide1.xml","slide2.xml"})
                    Require(Part(recovered,"ppt/slides/"+slide).Root.Value.Contains(marker),"Recover each PPTX slide");
            } else {
                Require(Part(recovered,"content.xml").Descendants().Count(node=>node.Name.LocalName=="page" &&
                    node.Value.Contains(marker))==2,"Recover both ODP slides");
            }
            string output=Path.Combine(evidence,"slide-structure"+suffix);
            Require(await shell.SaveDocument(tab,output),"Publish reordered presentation " + suffix);
            using(var package=ZipFile.OpenRead(output)) {
                string prefix=suffix==".pptx" ? "ppt/media/" : "Pictures/";
                Require(package.Entries.Where(entry=>entry.FullName.StartsWith(prefix,StringComparison.Ordinal) &&
                    entry.Name.EndsWith(".png",StringComparison.OrdinalIgnoreCase)).Any(entry=>{
                        using(var stream=entry.Open())
                        using(var image=new Bitmap(stream)) {
                            return image.Size==new Size(50,30) &&
                                image.GetPixel(8,8).ToArgb()==Color.FromArgb(210,85,64).ToArgb();
                        }
                    }),"Independent decode finds the embedded picture unchanged " + suffix);
            }
            await CloseTemplate(shell,tab,"Close edited presentation " + suffix);
            Require(await shell.OpenDocument(output),"Reopen reordered presentation " + suffix);
            tab=shell.Current;
            Require((await read()).SequenceEqual(new[]{true,true}),"Reopened presentation preserves both slides " + suffix);
            await CheckNativeNotes(tab,PresenterCue,"after reopening "+suffix);
            if(suffix==".pptx") await CheckSlideShow(shell,tab,evidence,"slide-show");
            await CloseTemplate(shell,tab,"Close reopened presentation " + suffix);
            Require(original.SequenceEqual(File.ReadAllBytes(source)),"Preserve the original presentation " + suffix);
        }
        if(startArabic) await SetSheetTestLanguage(shell,true);
    }

    static async Task<string> CapturePresentationRecovery(Shell shell,DocumentTab tab,string evidence,string filename)
    {
        await Wait(()=>tab.Dirty,"Presentation has unsaved edits before recovery");
        string checkpoint=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoDocs","Recovery",tab.RecoveryId+Path.GetExtension(filename)+".recovery");
        await shell.CheckpointEdits();
        await Wait(()=>File.Exists(checkpoint) && !tab.Busy,"Write the protected presentation checkpoint " + filename);
        byte[] content=ProtectedData.Unprotect(File.ReadAllBytes(checkpoint),null,DataProtectionScope.CurrentUser);
        string snapshot=Path.Combine(evidence,filename);
        File.WriteAllBytes(snapshot,content);
        Require(tab.Dirty && !tab.HasSaveTarget,"Recovery keeps edits dirty and preserves the original save target");
        return snapshot;
    }

    const string PresenterCue="Presenter cue · مُلاحَظات العَرْض\nNext slide · التَّالي";

    static async Task CheckNativeNotes(DocumentTab tab,string expected,string step)
    {
        var state=await tab.Editor.Call(new {cmd="slide_pages",tab=tab.Id});
        var notes=((System.Collections.IEnumerable)state["notes"]).Cast<string>().ToArray();
        var empty=((System.Collections.IEnumerable)state["empty_notes"]).Cast<object>().ToArray();
        Require(notes.SequenceEqual(new[]{"",expected}) && empty.SequenceEqual(new object[]{true,expected==""}),
            "Native notes on original and duplicated slides "+step+" "+tab.Extension);
    }

    static async Task CheckSlideNotes(Shell shell,DocumentTab tab)
    {
        await CheckNativeNotes(tab,"","before adding");
        var opened=new TaskCompletionSource<bool>();
        shell.BeginInvoke((Action)(async delegate {
            try {
                await ClickFormattingCommand(shell,tab,"slideFormatting","slide_add_notes");
                opened.TrySetResult(true);
            } catch(Exception error) { opened.TrySetException(error); }
        }));
        await Wait(()=>Application.OpenForms["PresenterNotes"]!=null || opened.Task.IsCompleted,"Open actual presenter notes dialog");
        var dialog=Application.OpenForms["PresenterNotes"];
        if(dialog==null && opened.Task.IsCompleted) await opened.Task;
        Require(dialog!=null,"Add notes to the current slide " + tab.Extension + " " + shell.LastError);
        var text=(TextBox)dialog.Controls.Find("notes",true).Single();
        text.Text=PresenterCue.Replace("\n",Environment.NewLine);
        ((Button)dialog.Controls.Find("insert",true).Single()).PerformClick();
        await opened.Task;
        Require(shell.LastError==null,"Add bilingual presenter notes " + shell.LastError);
        await CheckNativeNotes(tab,PresenterCue,"after adding");
        await ClickFormattingCommand(shell,tab,"slideFormatting","undo");
        var menu=(ToolStripDropDownButton)Item(shell,"Slide tools");
        menu.ShowDropDown();
        var add=(ToolStripMenuItem)menu.DropDownItems.Find("slide_add_notes",false).Single();
        await Wait(()=>add.Enabled,"Undo restores the empty native notes placeholder");
        menu.HideDropDown();
        await CheckNativeNotes(tab,"","after undo");
        await ClickFormattingCommand(shell,tab,"slideFormatting","redo");
        await CheckNativeNotes(tab,PresenterCue,"after redo");
    }

    static async Task CheckSlideShow(Shell shell,DocumentTab tab,string evidence,string capture)
    {
        var menu=Children(shell).OfType<ToolStrip>().SelectMany(bar=>bar.Items.OfType<ToolStripDropDownButton>())
            .Single(item=>item.Name=="slideFormatting");
        menu.ShowDropDown();
        var show=(ToolStripMenuItem)menu.DropDownItems.Find("slide_show",false).Single();
        await Wait(()=>show.Enabled,"Enable native slideshow from the first slide");
        show.PerformClick();
        menu.HideDropDown();
        await WaitForSlideShow(tab,true);
        uint engine;
        GetWindowThreadProcessId(tab.Child,out engine);
        await Wait(()=>{
            uint foreground;
            GetWindowThreadProcessId(GetForegroundWindow(),out foreground);
            return foreground==engine;
        },"Focus the actual native slideshow");
        Capture(shell,evidence,capture);
        Key(Keys.Escape);
        await WaitForSlideShow(tab,false);
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Return to the embedded slide editor");
    }

    static async Task WaitForSlideShow(DocumentTab tab,bool running)
    {
        var clock=Stopwatch.StartNew();
        do {
            var state=await tab.Editor.Call(new {cmd="slide_show_running",tab=tab.Id});
            if((bool)state["running"]==running) return;
            await Task.Delay(40);
        } while(clock.ElapsedMilliseconds<12000);
        throw new InvalidOperationException("Native slideshow did not reach running=" + running);
    }

    static async Task CheckLegacyPresentation(Shell shell,string evidence,string fixtures)
    {
        string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-slides","legacy-text.ppt"));
        byte[] original=File.ReadAllBytes(source);
        Require(await shell.OpenDocument(source),"Open a bounded PowerPoint 97–2003 deck " + shell.LastError);
        var tab=shell.Current;
        Require(tab.Extension==".ppt" && !tab.HasSaveTarget && !tab.ReadOnly &&
            Shell.IsChild(tab.Surface.Handle,tab.Child),"Legacy presentation embeds as an editable deck");
        await ClickFormattingCommand(shell,tab,"slideFormatting","duplicate_slide");
        string recovered=await CapturePresentationRecovery(shell,tab,evidence,"legacy-recovery.pptx");
        string checkpoint=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoDocs","Recovery",tab.RecoveryId+".pptx.recovery");
        string path=Path.Combine(evidence,"legacy-edited.ppt");
        Require(await shell.SaveDocument(tab,path),"Publish edited binary presentation " + shell.LastError);
        await CloseTemplate(shell,tab,"Close edited binary presentation");
        Require(!File.Exists(checkpoint),"A clean close removes the legacy recovery checkpoint");
        Require(await shell.OpenDocument(path),"Reopen edited binary presentation " + shell.LastError);
        tab=shell.Current;
        string rich=Path.Combine(evidence,"legacy-reopened.pptx");
        Require(await shell.SaveDocument(tab,rich,"save_copy"),"Publish a rich copy of the reopened legacy presentation");
        foreach(string presentation in new[]{rich,recovered}) {
            for(int index=1;index<=2;index++) {
                string text=Part(presentation,"ppt/slides/slide"+index+".xml").Root.Value;
                Require(text.Contains("Mo Slides legacy") && text.Contains("عرض قديم"),
                    "Binary slide preserves its bilingual text in " + Path.GetFileName(presentation));
            }
        }
        Require(await shell.ExportDocument(tab,Path.Combine(evidence,"legacy-reopened.pdf")),"Live legacy presentation PDF export");
        await CloseTemplate(shell,tab,"Close reopened legacy presentation");
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"Preserve the original legacy presentation");
    }

    static async Task<string> RunNativeModelProbe(DocumentTab tab,string fixtures,string scriptName,string argument)
    {
        string program=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"runtime","program");
        string home=Directory.GetDirectories(program,"python-core-*").Single();
        uint pid;
        GetWindowThreadProcessId(tab.Child,out pid);
        var pipePattern=new System.Text.RegularExpressions.Regex(@"--accept=pipe,name=(modocs_edit_[a-f0-9]{32});urp");
        string pipe=null;
        // Windows can leave the --accept argument on the soffice launcher.
        // Only inspect the actual child-window owner and its packaged launcher.
        for(int i=0;i<2;i++) {
            using(var proc=new System.Management.ManagementObject("Win32_Process.Handle=\""+pid+"\"")) {
                string binary=(string)proc["ExecutablePath"];
                Require(String.Equals(Path.GetDirectoryName(binary),program,StringComparison.OrdinalIgnoreCase)
                    && (Path.GetFileName(binary).Equals("soffice.bin",StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(binary).Equals("soffice.exe",StringComparison.OrdinalIgnoreCase)),"Identify the packaged Office process");
                var match=pipePattern.Match((string)proc["CommandLine"]);
                if(match.Success) { pipe=match.Groups[1].Value;break; }
                pid=(uint)proc["ParentProcessId"];
            }
        }
        Require(pipe!=null,"Locate the selected embedded Office connection");
        string script=Path.GetFullPath(Path.Combine(fixtures,"..","..","..","src","windows","shell","test","workspace",scriptName));
        var start=new ProcessStartInfo(Path.Combine(home,"bin","python.exe"),
            "-B -s \""+script+"\" "+pipe+" "+tab.Id+" \""+argument+"\"") {
            WorkingDirectory=program,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        start.EnvironmentVariables["PATH"]=program+";"+start.EnvironmentVariables["PATH"];
        start.EnvironmentVariables["PYTHONHOME"]=home;
        start.EnvironmentVariables["PYTHONPATH"]=program;
        start.EnvironmentVariables["UNO_PATH"]=program;
        start.EnvironmentVariables["URE_BOOTSTRAP"]="vnd.sun.star.pathname:"+Path.Combine(program,"fundamental.ini");
        start.EnvironmentVariables["PYTHONIOENCODING"]="utf-8";
        using(var probe=Process.Start(start)) {
            var output=probe.StandardOutput.ReadToEndAsync();
            var error=probe.StandardError.ReadToEndAsync();
            try { await Wait(()=>probe.HasExited,"Complete the native model probe",30000); }
            finally { if(!probe.HasExited) probe.Kill(); }
            Console.Error.Write(await error);
            Require(probe.ExitCode==0,"Native model probe "+scriptName);
            return await output;
        }
    }

    static async Task NativeSlideControl(DocumentTab tab,string fixtures,string operation) {
        Console.Write(await RunNativeModelProbe(tab,fixtures,"slide_native_control.py",operation));
    }

    static async Task CheckArabicCloseCase(Shell shell,string evidence,string fixtures,string phase)
    {
        const string original="A🟦 مُهندس ۖ سَ",cleared="A🟦 مهندس ۖ سَ",final="A🟦 مَهندس ۖ سَ";
        Console.WriteLine("{0}: Arabic startup, standard memory, Windows build {1}, x64={2}",
            phase,Environment.OSVersion.Version,Environment.Is64BitProcess);
        if(phase=="slide-case-readback") {
            foreach(string name in new[]{"a","b","c"}) {
                string output=Path.Combine(evidence,"..","slide-case-"+name,"result.odp");
                Require(await shell.OpenDocument(Path.GetFullPath(output)),"Reopen case "+name);
                var state=await shell.Current.Editor.Call(new {cmd="slide_pages",tab=shell.Current.Id});
                var pages=((System.Collections.IEnumerable)state["texts"]).Cast<string>().ToArray();
                string expected=name=="a" ? original : final;
                Require(pages.Length==1 && pages[0].Split(new[]{'\n'},StringSplitOptions.RemoveEmptyEntries)
                    .SequenceEqual(new[]{expected}),"Read the exact reopened shape text for case "+name);
                Console.WriteLine("Case {0}: reopened ODP and verified the full text",name);
                await CloseTemplate(shell,shell.Current,"Close readback "+name);
            }
            return;
        }
        string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-slides","arabic-input.odp"));
        byte[] input=File.ReadAllBytes(source);
        Require(await shell.OpenDocument(source),"Open the common test ODP");
        var tab=shell.Current;
        var locale=await tab.Editor.Call(new {cmd="ui_locale",tab=tab.Id});
        Require((string)locale["locale"]=="ar","Use the same Arabic Impress locale");
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus the common test ODP");
        await SelectArabicSlideShape(tab,original);
        bool edit=phase!="slide-case-a",native=phase=="slide-case-c";
        if(edit) {
            Require(!await EditArabicObjectText(shell,"clear",null,false,true),"Cancel preview");
            await CheckSelectedSlideText(tab,original,"Cancelled preview preserves all text");
            if(native) await NativeSlideControl(tab,fixtures,"clear");
            else Require(await EditArabicObjectText(shell,"clear",null,true,true),"Confirm scoped removal");
            await CheckSelectedSlideText(tab,cleared,"Clear only the selected damma");
            Require(await shell.ArabicEdit("undo",null),"Undo the selected edit");
            await CheckSelectedSlideText(tab,original,"Undo restored the full source text");
            Require(await shell.ArabicEdit("redo",null),"Redo the selected edit");
            await CheckSelectedSlideText(tab,cleared,"Redo removed only the selected damma");
            if(native) await NativeSlideControl(tab,fixtures,"insert");
            else Require(await EditArabicObjectText(shell,"insert","َ",true,true),"Insert at the selected caret");
        }
        await CheckSelectedSlideText(tab,edit ? final : original,"Verify exact final live text");
        string result=Path.Combine(evidence,"result.odp");
        Require(await shell.SaveDocument(tab,result),"Save the comparison result");
        Require(Part(result,"content.xml").Descendants().Any(n=>n.Name.LocalName=="p" && n.Value==(edit ? final : original)),
            "Verify exact independently saved text");
        Require(input.SequenceEqual(File.ReadAllBytes(source)),"Original test ODP bytes preserved");
        uint enginePid;
        GetWindowThreadProcessId(tab.Child,out enginePid);
        using(var engine=Process.GetProcessById((int)enginePid)) {
            var handle=engine.Handle;
            try { await CloseTemplate(shell,tab,"Close "+phase); }
            finally {
                Console.WriteLine("{0}: engine PID={1} exited={2} exitCode={3}",phase,enginePid,
                    engine.HasExited,engine.HasExited ? engine.ExitCode.ToString("X8") : "running");
            }
        }
    }

    static async Task CheckArabicSlide(Shell shell,string evidence,string fixtures,string extension)
    {
        string source=Path.GetFullPath(Path.Combine(fixtures,"..","windows-slides","arabic-input"+extension));
        byte[] original=File.ReadAllBytes(source);
        bool startArabic=WorkspaceSettings.Read("Language","en")=="ar";
        if(!startArabic) await SetSheetTestLanguage(shell,true);
        Require(await shell.OpenDocument(source),"Open bilingual slide shape " + shell.LastError);
        var tab=shell.Current;
        var locale=await tab.Editor.Call(new {cmd="ui_locale",tab=tab.Id});
        Require((string)locale["locale"]=="ar","Arabic Impress editor locale");
        await shell.FocusTab(tab);
        await Wait(()=>NativeKeyboard.EditorFocused(tab),"Focus the embedded Impress editor");
        const string originalText="A🟦 مُهندس ۖ سَ",clearedText="A🟦 مهندس ۖ سَ",finalText="A🟦 مَهندس ۖ سَ";
        await SelectArabicSlideShape(tab,originalText);
        Capture(shell,evidence,"slide-arabic-selected");
        Require(!await EditArabicObjectText(shell,"clear",null,false,true),"Cancel slide diacritic removal");
        await CheckSelectedSlideText(tab,originalText,"Cancellation preserves the full original text");
        Require(await EditArabicObjectText(shell,"clear",null,true,true),"Clear only the selected slide mark");
        await CheckSelectedSlideText(tab,clearedText,"Confirmation removes only the selected damma");
        Require(await ClickSlideArabicCommand(shell,"undo"),"Undo Mo Arabic slide text");
        await CheckSelectedSlideText(tab,originalText,"Undo restores the selected damma");
        Require(await ClickSlideArabicCommand(shell,"redo"),"Redo Mo Arabic slide text");
        await CheckSelectedSlideText(tab,clearedText,"Redo removes only that damma");
        Require(await EditArabicObjectText(shell,"insert","َ",true,true),"Insert at the chosen slide caret");
        var menu=(ToolStripDropDownButton)Item(shell,"أدوات الشرائح");
        menu.ShowDropDown();
        var duplicate=(ToolStripMenuItem)menu.DropDownItems.Find("duplicate_slide",false).Single();
        await Wait(()=>duplicate.Enabled,"Read native slide tool availability");
        Require(menu.DropDown.RightToLeft==RightToLeft.Yes && duplicate.AccessibleName=="تكرار الشريحة",
            "Arabic slide menu and accessible name");
        Capture(shell,evidence,"slide-tools-ar");
        menu.HideDropDown();
        string output=Path.Combine(evidence,"arabic-slide"+extension);
        Require(await shell.SaveDocument(tab,output),"Save scoped slide text " + shell.LastError);
        CheckSavedArabicSlide(source,output,extension,finalText);
        await CloseTemplate(shell,tab,"Close edited Arabic slide " + extension);
        Require(await shell.OpenDocument(output),"Reopen Arabic slide " + extension);
        var reopened=shell.Current;
        var state=await reopened.Editor.Call(new {cmd="slide_pages",tab=reopened.Id});
        var texts=((System.Collections.IEnumerable)state["texts"]).Cast<string>().ToArray();
        Require(texts.Length==1 && texts[0].Split(new[]{'\n'},StringSplitOptions.RemoveEmptyEntries)
            .SequenceEqual(new[]{finalText}),"Read the exact reopened Arabic slide text " + extension);
        if(extension==".odp") await CheckSlidePrinting(shell,reopened,evidence);
        await CloseTemplate(shell,reopened,"Close reopened Arabic slide " + extension);
        Require(original.SequenceEqual(File.ReadAllBytes(source)),"Preserve the original bilingual presentation " + extension);
        Console.WriteLine("PASS Mo Arabic toolbar, undo/redo, saved formatting, close and exact native reopen: " + extension);
        if(!startArabic) await SetSheetTestLanguage(shell,false);
    }

    static void CheckSavedArabicSlide(string source,string output,string extension,string expected)
    {
        bool odp=extension==".odp";
        var content=Part(output,odp ? "content.xml" : "ppt/slides/slide1.xml");
        var paragraph=content.Descendants().Single(node=>node.Name.LocalName=="p" && node.Value==expected);
        var prefix=paragraph.Elements().First();
        if(!odp) {
            foreach(string path in new[]{source,output}) {
                var run=Part(path,"ppt/slides/slide1.xml").Descendants()
                    .Single(node=>node.Name.LocalName=="r" && node.Value=="A");
                Require(run.Descendants().Any(node=>node.Name.LocalName=="srgbClr" && (string)node.Attribute("val")=="157030")
                    && run.Descendants().Any(node=>node.Name.LocalName=="latin" && (string)node.Attribute("typeface")=="Arial"),
                    "Preserve the colored Arial prefix run in PPTX");
            }
            return;
        }
        string style=(string)prefix.Attributes().Single(attribute=>attribute.Name.LocalName=="style-name");
        Require(prefix.Value=="A" && content.Descendants().Any(node=>node.Name.LocalName=="style" &&
            node.Attributes().Any(attribute=>attribute.Name.LocalName=="name" && attribute.Value==style) &&
            node.Elements().Any(properties=>properties.Attributes().Any(attribute=>attribute.Name.LocalName=="color" &&
                attribute.Value.Equals("#157030",StringComparison.OrdinalIgnoreCase)))),
            "Preserve the original colored prefix run in ODP");
        Func<string,string[]> standardFonts=path=>Part(path,"styles.xml").Descendants()
            .Single(node=>node.Name.LocalName=="style" &&
                node.Attributes().Any(attribute=>attribute.Name.LocalName=="name" && attribute.Value=="standard"))
            .Elements().Single(node=>node.Name.LocalName=="text-properties").Attributes()
            .Where(attribute=>new[]{"font-name","font-name-asian","font-name-complex"}.Contains(attribute.Name.LocalName))
            .OrderBy(attribute=>attribute.Name.LocalName).Select(attribute=>attribute.Value).ToArray();
        string[] fonts=standardFonts(source);
        Require(fonts.Length==3 && fonts.SequenceEqual(standardFonts(output)),"Preserve the three ODP script fonts");
    }

    static async Task CheckSelectedSlideText(DocumentTab tab,string expected,string message)
    {
        var selected=await tab.Editor.Call(new {cmd="arabic",tab=tab.Id,action="slide_prepare"});
        Require((string)selected["state"]=="text" && (string)selected["text"]==expected,message);
    }

    static async Task SelectArabicSlideShape(DocumentTab tab,string expected)
    {
        Key(Keys.Escape);
        // The fixture also has two editable layout placeholders. Tab cycles
        // through native drawing objects. Read after the Windows input queue
        // settles and let a delayed first press finish a second circuit.
        await Task.Delay(60);
        for(int index=0;index<6;index++) {
            Require(NativeKeyboard.EditorFocused(tab),"Impress owns the keyboard during shape navigation");
            Key(Keys.Tab);
            await Task.Delay(60);
            var selected=await tab.Editor.Call(new {cmd="arabic",tab=tab.Id,action="slide_prepare"});
            if((string)selected["state"]=="text" && (string)selected["text"]==expected) return;
        }
        throw new InvalidOperationException("Tab navigation did not select the exact bilingual slide shape");
    }

    static async Task CheckSlidePrinting(Shell shell,DocumentTab tab,string evidence)
    {
        string folder=Directory.CreateDirectory(Path.Combine(evidence,"slide-print")).FullName;
        Require(await shell.ExportDocument(tab,Path.Combine(folder,"export.pdf")),"Export Arabic slide PDF " + shell.LastError);
        var preview=shell.PrintTab(tab,true);
        IntPtr window=IntPtr.Zero;
        await Wait(()=>{
            window=VisibleHelperWindow(tab.PrintProcess,null,"معاينة الطباعة");
            return window!=IntPtr.Zero || preview.IsCompleted;
        },"Show the actual localized slide print preview",45000);
        Require(window!=IntPtr.Zero,"Arabic slide print preview window");
        await Wait(()=>PreviewShowsPaper(window,landscape:true),"Render the landscape slide preview",15000);
        Capture(shell,evidence,"slide-print-preview-ar");
        Require(PostMessage(window,0x0010,IntPtr.Zero,IntPtr.Zero),"Close the actual slide print preview");
        await Wait(()=>preview.IsCompleted,"Slide preview dismissed");
        await preview;
        Require(shell.DiagnosticReport.Contains("print-preview completed"),"Native preview completed");

        var original=shell.PrintLauncher;
        try {
            shell.PrintLauncher=(path,isPreview)=>new ProcessStartInfo(Application.ExecutablePath,"virtual-printer \""+path+"\"") {
                WorkingDirectory=folder,UseShellExecute=false,RedirectStandardInput=true
            };
            await shell.PrintTab(tab,false);
            Require(File.Exists(Path.Combine(folder,"calc-print-output.pdf")) &&
                shell.DiagnosticReport.Contains("print completed"),"Print the slide through the real Windows virtual driver");
        } finally {shell.PrintLauncher=original;}
    }

    [STAThread] static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "stalled-printer") { System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite); return 1; }
        if (args.Length == 2 && args[0] == "preview-parent") {
            using (var helper = Process.Start(Shell.PrinterStartInfo(args[1],true))) {
                Console.WriteLine(helper.Id);
                Console.Out.Flush();
                System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
            }
        }
        if (args.Length == 1 && args[0] == "no-printer") return 3;
        if ((args.Length == 2 || args.Length == 3) && args[0] == "virtual-printer") {
            string prefix=args.Length==3 && args[2]=="writer" ? "writer" : "calc";
            File.Copy(args[1], prefix+"-print-source.pdf");
            using (var document = new PdfPrintDocument(args[1], "MoDocs synthetic")) {
                document.PrintController = new StandardPrintController();
                document.PrinterSettings.PrinterName = "Microsoft Print to PDF";
                document.PrinterSettings.PrintToFile = true;
                document.PrinterSettings.PrintFileName = Path.GetFullPath(prefix+"-print-output.pdf");
                document.Print();
            }
            return 0;
        }
        // An unhandled UI exception would otherwise wait behind a dialog nobody can answer.
        if (args[0].StartsWith("language-",StringComparison.Ordinal) || args[0]=="batch")
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args[0]=="language-en" || args[0]=="language-ar") {
            WorkspaceSettings.Write("Language",args[0]=="language-ar" ? "ar" : "en");
            WorkspaceSettings.Write("TabLayout","horizontal");
            WorkspaceSettings.Write("NavigationPanel","off");
            WorkspaceSettings.Write("PropertiesPanel","off");
            WorkspaceSettings.Write("CompactRibbon","off");
            WorkspaceSettings.Write("RememberWorkspace","off");
        }
        if (args[0]=="tab-layout") {
            string startupLanguage=Environment.GetEnvironmentVariable("MODOCS_TAB_START_LANGUAGE");
            string startupPalette=Environment.GetEnvironmentVariable("MODOCS_TAB_START_PALETTE");
            WorkspaceSettings.Write("Language",startupLanguage=="en" ? "en" : "ar");
            WorkspaceSettings.Write("TabLayout","horizontal");
            WorkspaceSettings.Write("ThemePalette",startupPalette=="ocean" ? "ocean" : "violet");
            WorkspaceSettings.Write("Theme","dark");
            WorkspaceSettings.Write("NavigationPanel","off");
            WorkspaceSettings.Write("PropertiesPanel","off");
            WorkspaceSettings.Write("CompactRibbon","off");
            WorkspaceSettings.Write("RememberWorkspace","off");
            WorkspaceSettings.WritePaths("WorkspaceTabs",new string[0]);
        }
        if (args[0]=="workspace" || args[0]=="tab-layout") Console.WriteLine("Workspace startup settings: language={0} tabs={1} theme={2}/{3} navigation={4} properties={5}",
            WorkspaceSettings.Read("Language","default"),WorkspaceSettings.Read("TabLayout","horizontal"),
            WorkspaceSettings.Read("ThemePalette","ocean"),WorkspaceSettings.Read("Theme","auto"),
            WorkspaceSettings.Read("NavigationPanel","off"),WorkspaceSettings.Read("PropertiesPanel","off"));
        if (args[0] == "abnormal-exit") {
            using (var interrupted = new Shell()) Environment.Exit(17);
        }
        if (args[0] == "mixed") {
            using (var interrupted = Process.Start(Application.ExecutablePath,"abnormal-exit"))
                Require(interrupted.WaitForExit(15000) && interrupted.ExitCode == 17,"Abnormal startup marker fixture");
            Require(Shell.UseLowMemory("auto",4UL << 30) && !Shell.UseLowMemory("auto",(4UL << 30)+1) &&
                Shell.UseLowMemory("low",16UL << 30) && !Shell.UseLowMemory("standard",3UL << 30),"Automatic RAM threshold and overrides");
        }
        var activated = new List<Uri>();
        string writerMemory=args[0].StartsWith("writer-",StringComparison.Ordinal)
            ? Environment.GetEnvironmentVariable("MODOCS_WRITER_TEST_MEMORY") : null;
        bool slideComparison=args[0].StartsWith("slide-case-",StringComparison.Ordinal);
        if(slideComparison) WorkspaceSettings.Write("Language","ar");
        if (args[0].StartsWith("language-",StringComparison.Ordinal))
            writerMemory=Environment.GetEnvironmentVariable("MODOCS_R10_LANGUAGE_MEMORY");
        var shell = new Shell(uri => activated.Add(uri),slideComparison ? "standard" : writerMemory);
        Process exitPrinter = null;
        Task exitPrint = null;
        var shutdown = new Stopwatch();
        shell.Shown += async delegate {
            try {
                if (args[0] == "mixed") {
                    const string credit = "Mohammed Hussein | iegy.net";
                    var footer = Children(shell).OfType<WorkspaceFooter>().Single();
                    var link = footer.Items.OfType<ToolStripButton>().Single(item => item.AccessibleRole == AccessibleRole.Link);
                    Require(activated.Count == 0 && link.Text == credit && link.AccessibilityObject.Name == credit &&
                        link.RightToLeft == RightToLeft.No && footer.Visible && footer.TabStop, "Accessible publisher link; no automatic request");
                    footer.Focus(); link.Select(); Key(Keys.Enter);
                    await Wait(() => activated.Count == 1, "Keyboard publisher activation");
                    Require(activated.Single().AbsoluteUri == "https://iegy.net/", "Default-browser handoff destination");
                    await Mixed(shell, args[1], args[2]);
                    Require(await shell.OpenDocument(Path.Combine(args[2], "calc.xlsx")), "Open XLSX for shutdown");
                    var tab = shell.Current;
                    shell.PrintLauncher = StalledPrinter;
                    exitPrint = shell.PrintTab(tab,false);
                    await Wait(() => tab.PrintProcess != null, "Start blocked XLSX print before exit",45000);
                    exitPrinter = Process.GetProcessById(tab.PrintProcess.Id);
                    shutdown.Start();
                }
                else if (args[0] == "template-close" || args[0] == "immediate-close") {
                    await SetOptions(shell, true, true, true, false);
                    var path = Path.Combine(args[1], args[0] + ".docx");
                    await Template(shell, "محضر اجتماع", path);
                    int cycles = args[0] == "immediate-close" ? 64 : 12;
                    for (int i = 0; i < cycles; i++) {
                        Require(await shell.OpenDocument(path), "Reopen saved meeting template " + shell.LastError);
                        await CloseTemplate(shell, shell.Current, "Immediate close " + (i + 1));
                    }
                    Console.WriteLine("PASS {0} immediate reopen/close cycles in {1}", cycles, args[0]);
                } else if (args[0].StartsWith("writer-legacy-",StringComparison.Ordinal)) {
                    if (args[0]=="writer-legacy-after-mixed") {
                        var mixed=Directory.CreateDirectory(Path.Combine(args[1],"mixed")).FullName;
                        string slides=Path.Combine(args[2],"..","windows-slides");
                        await MixedCycles(shell,mixed,args[2],Path.GetFullPath(Path.Combine(slides,"impress.odp")),
                            Path.GetFullPath(Path.Combine(slides,"legacy-text.ppt")));
                    }
                    await SetOptions(shell,false,true,false,false);
                    var formats=args[0]=="writer-legacy-after-mixed" ? new[]{"rtf","doc"} :
                        new[]{args[0].Split('-')[2]};
                    var failures=new List<string>();
                    foreach(string format in formats) {
                        var folder=Directory.CreateDirectory(Path.Combine(args[1],format)).FullName;
                        try { await CheckLegacyWriterStages(shell,folder,args[2],format); }
                        catch(Exception ex) { failures.Add(format+": "+ex.Message); }
                    }
                    Require(failures.Count==0,String.Join(Environment.NewLine,failures));
                } else if (args[0].StartsWith("writer-",StringComparison.Ordinal)) {
                    await SetOptions(shell,false,true,false,false);
                    if(args[0]=="writer-odt") await CheckOdt(shell,args[1]);
                    else if(args[0]=="writer-image") await CheckWriterImage(shell,args[1]);
                    else if(args[0]=="writer-print") await CheckWriterPrint(shell,args[1],args[2]);
                    else if(args[0]=="writer-rtf") await CheckRtf(shell,args[1]);
                    else if(args[0]=="writer-doc") await CheckDoc(shell,args[1]);
                    else if(args[0]=="writer-templates") await CheckWriterTemplates(shell,args[1],args[2]);
                    else throw new ArgumentException("Unknown Writer scenario");
                }
                else if (args[0] == "sheets") {
                    await CheckCalcTemplate(shell,args[1],args[2]);
                    await CheckPivotCaption(shell,args[1],args[2]);
                    await CheckOpenDocumentSheet(shell,args[1],args[2]);
                    await CheckDelimitedSheets(shell,args[1],args[2]);
                    await CheckBinarySheet(shell,args[1],args[2]);
                    await CheckFeatureWorkbook(shell,args[1],args[2]);
                    await CheckChartPivotCreation(shell,args[1],args[2]);
                    await CheckSortFilterDirection(shell,args[1]);
                    await CheckArabicCell(shell,args[1],args[2]);
                }
                else if (args[0].StartsWith("web-",StringComparison.Ordinal)) await CheckWriterWebRecovery(shell,args[1],args[2],args[0]);
                else if (args[0].StartsWith("slide-case-",StringComparison.Ordinal)) await CheckArabicCloseCase(shell,args[1],args[2],args[0]);
                else if (args[0] == "slide-arabic" || args[0] == "slide-arabic-pptx")
                    await CheckArabicSlide(shell,args[1],args[2],args[0]=="slide-arabic" ? ".odp" : ".pptx");
                else if (args[0] == "slide-close") {
                    await CheckPresentationFormats(shell,args[1],args[2]);
                    await CheckSlideStructure(shell,args[1],args[2]);
                    Console.WriteLine("PASS native presentation teardown with presenter notes and slideshow");
                }
                else if (args[0]=="pdf-edit") {
                    await CheckBilingual(shell,args[1],args[2]);
                    await CheckPdfEdits(shell,args[1],args[2]);
                    await CheckPdfAdvanced(shell,args[1],args[2]);
                }
                else if (args[0]=="batch") {
                    await CheckBatch(shell,args[1],args[2]);
                    await CheckAutomation(shell,args[1]);
                    await CheckScan(shell,args[1],args[2]);
                    await CheckArchive(shell,args[1],args[2]);
                    await CheckText(shell,args[1]);
                    await CheckAutomationArchive(shell,args[1]);
                    await CheckImageFormats(shell,args[1]);
                    CheckScanTransfer(args[1]);
                }
                else if (args[0]=="automation-scale") await CheckAutomationScale(shell,args[1],args[2]);
                else if (args[0]=="language-en" || args[0]=="language-ar")
                    await CheckLanguageSwitch(shell,args[1],args[2],args[0]=="language-ar");
                else if (args[0]=="language-restart-ar" || args[0]=="language-restart-en") {
                    bool rtl=args[0]=="language-restart-ar";
                    CheckPublisherFooter(shell,rtl);
                    var language=FindLanguageButton(shell);
                    Require(language!=null && language.Text==WorkspaceText.Get("العربية",rtl),"Restart retains the selected language");
                    Capture(shell,args[1],"restarted-language");
                    Console.WriteLine("PASS persisted language after restart: "+(rtl ? "ar" : "en"));
                }
                else if (args[0] == "tab-layout") await CheckTabLayoutAfterLocaleSwitch(shell,args[1],args[2]);
                else if (args[0] == "workspace") await Exercise(shell, args[1]);
                else if (args[0] == "restart") await Restart(shell, args[1]);
                else throw new ArgumentException("Unknown workspace scenario");
                shell.Close();
            } catch (Exception ex) {
                Console.Error.WriteLine(ex);
                shell.ExportDiagnosticReport(Path.Combine(args[1],args[0] + "-failure-journal.txt"));
                Capture(shell, args[1], args[0] + "-failure");
                Environment.Exit(1);
            }
        };
        Application.Run(shell);
        if (exitPrinter != null) {
            using (exitPrinter) {
                Require(exitPrint.Status == TaskStatus.RanToCompletion && exitPrinter.HasExited &&
                    shutdown.Elapsed < TimeSpan.FromSeconds(10), "Clean shutdown during stalled XLSX print");
                Console.WriteLine("PASS shutdown during XLSX print in {0} ms", shutdown.ElapsedMilliseconds);
            }
        }
        return 0;
    }
}
