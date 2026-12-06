using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

// Workspace preferences are local to the signed-in Windows user. Only paths
// explicitly opened or starred by the user are kept, never document contents.
internal sealed class WorkspaceSettings
{
    const string Key = @"Software\iegy\MoDocs\Workspace";
    internal static string Read(string name, string fallback) {
        return Registry.GetValue(@"HKEY_CURRENT_USER\" + Key, name, fallback) as string ?? fallback;
    }
    internal static void Write(string name, string value) {
        using (var key = Registry.CurrentUser.CreateSubKey(Key)) key.SetValue(name, value);
    }
    internal static string[] Paths(string name) {
        return Registry.GetValue(@"HKEY_CURRENT_USER\" + Key, name, null) as string[] ?? new string[0];
    }
    internal static void WritePaths(string name,string[] values) {
        using (var key=Registry.CurrentUser.CreateSubKey(Key)) key.SetValue(name,values,RegistryValueKind.MultiString);
    }
    internal static void Update(string name, string path, bool add) {
        using (var key = Registry.CurrentUser.CreateSubKey(Key)) {
            var paths = ((string[])key.GetValue(name, new string[0])).Where(p =>
                !String.Equals(p, path, StringComparison.OrdinalIgnoreCase)).ToList();
            if (add) paths.Insert(0, path);
            key.SetValue(name, paths.Take(32).ToArray(), RegistryValueKind.MultiString);
        }
    }
    internal static void ClearRecent() {
        using (var key = Registry.CurrentUser.CreateSubKey(Key)) key.DeleteValue("Recent", false);
    }
}

// Native Button owns focus, activation and its accessibility peer. Paint only the tile.
internal class DashboardButton : Button
{
    readonly string detail;
    readonly WorkspaceIcons.Kind icon;
    readonly Color accent, surface, outline, selection;
    bool hover;

    internal DashboardButton(string title, string detail, WorkspaceIcons.Kind icon, Color accent,
        Color surface, Color ink, Color outline, Color selection)
    {
        Text=AccessibleName=title;
        AccessibleDescription=this.detail=detail;
        AccessibleRole=AccessibleRole.PushButton;
        this.icon=icon; this.accent=accent; this.outline=outline; this.selection=selection;
        this.surface=BackColor=surface; ForeColor=ink;
        FlatStyle=FlatStyle.Flat; Margin=new Padding(4); Size=new Size(130,76);
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.UserPaint,true);
    }

    protected override void OnMouseEnter(EventArgs e) { hover=true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover=false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        bool rtl=RightToLeft==RightToLeft.Yes;
        float scale=DeviceDpi/96f;
        int inset=(int)Math.Round(10*scale);
        int line=Font.Height;
        var background=hover || Focused ? selection : surface;
        g.Clear(Parent==null ? surface : Parent.BackColor);
        using(var fill=new SolidBrush(background))
        using(var border=new Pen(Focused ? accent : outline))
        using(var shape=WorkspaceStripRenderer.Rounded(new Rectangle(1,1,Width-3,Height-3),6*scale)) {
            g.FillPath(fill,shape);
            g.DrawPath(border,shape);
        }
        var position=new Point(rtl ? Width-inset-(int)Math.Round(20*scale) : inset,inset);
        WorkspaceIcons.Paint(g,icon,accent,position,scale);
        var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix;
        if(rtl) flags|=TextFormatFlags.RightToLeft|TextFormatFlags.Right;
        TextRenderer.DrawText(g,Text,Font,new Rectangle(inset,Height-inset-2*line,Width-2*inset,line),ForeColor,flags);
        TextRenderer.DrawText(g,detail,Font,new Rectangle(inset,Height-inset-line,Width-2*inset,line),accent,flags);
        if(Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g,new Rectangle(4,4,Width-8,Height-8),ForeColor,background);
    }
}

internal sealed class TemplateButton : DashboardButton
{
    internal TemplateButton(string title, string format, WorkspaceIcons.Kind icon, Color accent,
        Color surface, Color ink, Color outline, Color selection)
        : base(title,format,icon,accent,surface,ink,outline,selection) { }
}

internal sealed class RecentFileButton : Button
{
    readonly string extension;
    readonly Color border, selected;
    bool hover;

    internal RecentFileButton(string path,Color surface,Color ink,Color border,Color selected)
    {
        Text=AccessibleName=Path.GetFileName(path);
        Tag=path;
        extension=Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        AccessibleDescription=extension;
        AccessibleRole=AccessibleRole.PushButton;
        this.border=border; this.selected=selected;
        BackColor=surface; ForeColor=ink; Dock=DockStyle.Top;
        Margin=new Padding(3,2,3,2);
        FlatStyle=FlatStyle.Flat;
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.UserPaint,true);
    }

    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); SizeRow(); }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); SizeRow(); }
    void SizeRow() { Height=Math.Max(Font.Height+12,(int)Math.Ceiling(32*DeviceDpi/96f)); }
    protected override void OnMouseEnter(EventArgs e) { hover=true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover=false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var fill=hover || Focused ? selected : BackColor;
        e.Graphics.Clear(fill);
        using(var outline=new Pen(border)) e.Graphics.DrawRectangle(outline,0,0,Width-1,Height-1);
        if(Width<40) return;
        bool rtl=RightToLeft==RightToLeft.Yes;
        int inset=(int)Math.Ceiling(9*DeviceDpi/96f);
        var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
        int badge=Math.Min(TextRenderer.MeasureText(extension,Font).Width,Width/4);
        var fileRect=new Rectangle(rtl ? badge+2*inset : inset,0,Math.Max(1,Width-badge-3*inset),Height);
        var badgeRect=new Rectangle(rtl ? inset : Width-badge-inset,0,badge,Height);
        TextRenderer.DrawText(e.Graphics,Text,Font,fileRect,ForeColor,flags|TextFormatFlags.EndEllipsis|
            (rtl ? TextFormatFlags.Right : TextFormatFlags.Left));
        TextRenderer.DrawText(e.Graphics,extension,Font,badgeRect,ForeColor,flags|TextFormatFlags.EndEllipsis);
        if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics,new Rectangle(3,3,Width-6,Height-6),ForeColor,fill);
    }
}

// Keep the text and background paired when Windows highlights a dark toolbar
// button or the active document tab, including keyboard selection.
internal sealed class WorkspaceStripRenderer : ToolStripSystemRenderer
{
    Color menuSurface=SystemColors.Menu, menuInk=SystemColors.MenuText;
    Color selectedSurface=SystemColors.Highlight, selectedInk=SystemColors.HighlightText;

    internal void SetColors(Color surface,Color ink,Color selection,Color selectionInk)
    {
        menuSurface=surface;
        menuInk=ink;
        selectedSurface=selection;
        selectedInk=selectionInk;
    }

    static bool Highlighted(ToolStripItem item)
    {
        var button = item as ToolStripButton;
        return item.Enabled && (item.Selected || item.Pressed || (button!=null && button.Checked));
    }
    protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
    {
        var tab=e.Item as DocumentTabButton;
        if (tab!=null && tab.Checked) return;
        if (Highlighted(e.Item))
            PaintHighlight(e);
        else base.OnRenderButtonBackground(e);
    }
    protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e)
    {
        if(Highlighted(e.Item)) PaintHighlight(e);
        else base.OnRenderDropDownButtonBackground(e);
    }
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if(Highlighted(e.Item)) PaintHighlight(e);
        else if(!(e.ToolStrip is ToolStripDropDown)) base.OnRenderMenuItemBackground(e);
    }
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        if(e.ToolStrip is ToolStripDropDown) {
            using(var brush=new SolidBrush(menuSurface)) e.Graphics.FillRectangle(brush,e.AffectedBounds);
        } else if(e.ToolStrip is DocumentTabStrip && e.ToolStrip.Items.Count>0) {
            base.OnRenderToolStripBackground(e);
            var tab=(DocumentTabButton)e.ToolStrip.Items[0];
            var bounds=new Rectangle(0,0,e.ToolStrip.Width-1,e.ToolStrip.Height-1);
            Color outline=tab.Checked ? selectedInk : SystemInformation.HighContrast ? menuInk : Color.FromArgb(60,menuInk);
            using(var path=Rounded(bounds,7))
            using(var fill=new SolidBrush(tab.Checked ? selectedSurface : menuSurface))
            using(var pen=new Pen(outline)) {
                var mode=e.Graphics.SmoothingMode;
                e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
                e.Graphics.FillPath(fill,path);
                e.Graphics.DrawPath(pen,path);
                e.Graphics.SmoothingMode=mode;
            }
        } else base.OnRenderToolStripBackground(e);
    }
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using(var brush=new SolidBrush(menuSurface)) e.Graphics.FillRectangle(brush,e.AffectedBounds);
    }
    void PaintHighlight(ToolStripItemRenderEventArgs e)
    {
        using(var brush=new SolidBrush(selectedSurface)) e.Graphics.FillRectangle(brush,new Rectangle(Point.Empty,e.Item.Size));
    }
    internal static GraphicsPath Rounded(Rectangle bounds,float radius)
    {
        var path=new GraphicsPath();
        float diameter=Math.Min(radius*2,Math.Min(bounds.Width,bounds.Height));
        if (diameter<=1) { path.AddRectangle(bounds); return path; }
        path.AddArc(bounds.Left,bounds.Top,diameter,diameter,180,90);
        path.AddArc(bounds.Right-diameter,bounds.Top,diameter,diameter,270,90);
        path.AddArc(bounds.Right-diameter,bounds.Bottom-diameter,diameter,diameter,0,90);
        path.AddArc(bounds.Left,bounds.Bottom-diameter,diameter,diameter,90,90);
        path.CloseFigure();
        return path;
    }
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var tab=e.Item as DocumentTabButton;
        if(tab!=null) {
            e.TextFormat|=TextFormatFlags.EndEllipsis;
            if(tab.Checked || (SystemInformation.HighContrast && Highlighted(tab))) e.TextColor=selectedInk;
        }
        else if (Highlighted(e.Item)) e.TextColor = selectedInk;
        else if(e.Item.Enabled && e.ToolStrip is ToolStripDropDown) e.TextColor=menuInk;
        base.OnRenderItemText(e);
    }
}

internal sealed partial class Shell
{
    readonly Panel home = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(28,18,28,18) };
    readonly ToolStrip header = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(10,6,10,6) };
    readonly ToolStripLabel wordmark = new ToolStripLabel("MoDocs");
    readonly ToolStripLabel section = new ToolStripLabel();
    readonly ToolStripButton homeLink = new ToolStripButton(), findLink = new ToolStripButton(), settingsLink = new ToolStripButton();
    readonly ToolStripButton homeLanguage = new ToolStripButton {
        Name="homeLanguage",Alignment=ToolStripItemAlignment.Right,Overflow=ToolStripItemOverflow.Never
    };
    readonly ToolStripButton star = new ToolStripButton();
    readonly ToolStripStatusLabel homeAppearance = new ToolStripStatusLabel();
    readonly ToolStripStatusLabel documentState = new ToolStripStatusLabel();
    readonly WorkspaceStripRenderer workspaceRenderer = new WorkspaceStripRenderer();
    bool dark, highContrast, homeSelected, homeDirty = true;
    WorkspaceTheme theme;
    string appearance;
    Color Canvas { get { return highContrast ? SystemColors.Window : theme.Canvas(dark); } }
    Color Card { get { return highContrast ? SystemColors.Window : theme.Card(dark); } }
    Color Ink { get { return highContrast ? SystemColors.WindowText : theme.Ink(dark); } }
    Color HeaderInk { get { return highContrast ? SystemColors.WindowText : Color.White; } }
    Color AccentInk(Color background) { return highContrast ? SystemColors.HotTrack : theme.AccentText(background); }

    void InitWorkspace()
    {
        arabic = WorkspaceSettings.Read("Language", arabic ? "ar" : "en") == "ar";
        theme = WorkspaceTheme.Find(WorkspaceSettings.Read("ThemePalette", "ocean"));
        appearance = WorkspaceTheme.NormalizeMode(WorkspaceSettings.Read("Theme", "auto"));
        dark = WorkspaceTheme.IsDark(appearance);
        highContrast = SystemInformation.HighContrast;
        wordmark.Font = new Font("Segoe UI", 15, FontStyle.Bold);
        wordmark.Image = Icon.ToBitmap(); wordmark.Margin = new Padding(5,0,18,0);
        section.Margin = new Padding(6,0,12,0);
        header.Items.AddRange(new ToolStripItem[] { wordmark, homeLink, findLink, settingsLink, homeLanguage });
        header.Renderer = tools.Renderer = status.Renderer = workspaceRenderer;
        status.Items.Insert(2,homeAppearance);
        status.Items.Insert(3,documentState);
        tabs.SetStripRenderer(workspaceRenderer);
        tabContext.Renderer=workspaceRenderer;
        tools.Items.Insert(0,section);
        tools.Items.Insert(tools.Items.IndexOf(buttons["language"]),star);
        Bind(homeLink,"home"); Bind(findLink,"search"); Bind(settingsLink,"settings"); Bind(star,"star");
        Bind(homeLanguage,"language");
        InitTabs();
        InitWorkspaceView();
        InitWriterTools();
        GroupWorkspaceCommands();
        RefreshGlyphs();
        SystemEvents.UserPreferenceChanged += SystemAppearanceChanged;
        Disposed += delegate { SystemEvents.UserPreferenceChanged -= SystemAppearanceChanged; homePaths.Dispose(); };
        InitArabic();
        arabicMenu.DropDown.Renderer=tabsLink.DropDown.Renderer=viewLink.DropDown.Renderer=workspaceRenderer;
        header.TabStop = tools.TabStop = true;
        header.AccessibleRole = tools.AccessibleRole = AccessibleRole.ToolBar;
        home.AccessibleRole = AccessibleRole.Pane;
    }

    void RefreshGlyphs()
    {
        var ink = AccentInk(Card);
        WorkspaceIcons.Set(buttons["new"], WorkspaceIcons.Kind.New, ink);
        WorkspaceIcons.Set(buttons["open"], WorkspaceIcons.Kind.Open, ink);
        WorkspaceIcons.Set(buttons["save"], WorkspaceIcons.Kind.Save, ink);
        WorkspaceIcons.Set(buttons["writerSearch"], WorkspaceIcons.Kind.Search, ink);
        WorkspaceIcons.Set(buttons["export"], WorkspaceIcons.Kind.Export, ink);
        WorkspaceIcons.Set(buttons["language"], WorkspaceIcons.Kind.Language, ink);
        WorkspaceIcons.Set(star, WorkspaceIcons.Kind.Favorite, ink);
        WorkspaceIcons.Set(homeLink, WorkspaceIcons.Kind.Home, HeaderInk);
        WorkspaceIcons.Set(findLink, WorkspaceIcons.Kind.Search, HeaderInk);
        WorkspaceIcons.Set(settingsLink, WorkspaceIcons.Kind.Settings, HeaderInk);
        WorkspaceIcons.Set(homeLanguage, WorkspaceIcons.Kind.Language, HeaderInk);
    }

    void SystemAppearanceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (!IsHandleCreated || IsDisposed) return;
        try { BeginInvoke((Action)delegate { ApplyAppearance(theme, appearance); }); }
        catch (InvalidOperationException) { /* The window closed before the notification arrived. */ }
    }

    void ApplyAppearance(WorkspaceTheme next, string mode)
    {
        bool nextDark = WorkspaceTheme.IsDark(mode), nextHighContrast = SystemInformation.HighContrast;
        bool changed = theme != next || dark != nextDark || highContrast != nextHighContrast;
        theme = next;
        appearance = mode;
        dark = nextDark;
        highContrast = nextHighContrast;
        if (!changed) return;
        RefreshGlyphs();
        foreach (var page in tabs.Pages) {
            if (page.ImageView != null) Colorize(page.ImageView);
            if (page.TextView != null) { var themed = page.TextView; themed.Quiet(delegate { Colorize(themed); }); themed.Recolor(); }
            if (page.PdfView != null) Colorize(page.PdfView);
        }
        NewHome();
    }

    void Bind(ToolStripButton button, string action) {
        button.Click += async delegate { await Command(action); };
    }
    void RefreshWorkspace()
    {
        bool showHome = tabs.Pages.Count == 0 || homeSelected;
        home.Visible = showHome; tabs.Visible = !showHome;
        var dir = arabic ? RightToLeft.Yes : RightToLeft.No;
        workspaceRenderer.SetColors(Card,Ink,highContrast ? SystemColors.Highlight : theme.Selection(dark),
            highContrast ? SystemColors.HighlightText : Ink);
        header.RightToLeft = home.RightToLeft = dir;
        header.BackColor=highContrast ? SystemColors.Window : theme.Primary; header.ForeColor=HeaderInk;
        home.BackColor=BackColor=Canvas; tools.BackColor=Card;
        tools.ForeColor=Ink;
        StyleFooter(status);
        homeAppearance.Visible=showHome;
        homeAppearance.Text=L(theme.Name)+" · "+L(dark ? "Dark" : "Light");
        if(tools.OverflowButton.HasDropDownItems) tools.OverflowButton.DropDown.Renderer=workspaceRenderer;
        tabs.BackColor=Canvas;
        foreach (var page in tabs.Pages) page.BackColor=page.Surface.BackColor=Canvas;
        tabs.UpdateHeaders(dir,Card,Ink,highContrast ? SystemColors.HighlightText : Ink,L("Open documents"),verticalTabs,TabLabel("pinned"),
            L("Unsaved changes"),L("Close tab {0}"));
        header.AccessibleName=L("Workspace navigation");
        home.AccessibleName=homeLink.Text=L("Home");
        findLink.Text=L("Find a tool");
        WorkspaceText.Describe(homeLink);
        WorkspaceText.Describe(findLink,null,"Ctrl+K");
        settingsLink.Text=L("Settings");
        WorkspaceText.Describe(settingsLink,L("Open workspace settings"));
        homeLanguage.Available=showHome;
        homeLanguage.Text=L("العربية");
        WorkspaceText.Describe(homeLanguage,L("Switch the interface language"));
        tabsLink.Text=TabLabel("tabs");
        WorkspaceText.Describe(tabsLink);
        foreach (ToolStripItem item in header.Items) item.ForeColor=HeaderInk;
        var tab=Current;
        documentState.Available=!showHome && tab!=null;
        documentState.Text=tab==null ? "" : L(tab.Opening ? "Loading document…" : tab.Dirty ? "Unsaved changes" :
            tab.ReadOnly && tab.PdfView == null ? "View only" : "Editable");
        section.Text=showHome ? L("Workspace") : tab == null ? "" : tab.Extension.Substring(1).ToUpperInvariant();
        section.ForeColor=AccentInk(Card);
        tools.AccessibleName=L("Contextual ribbon");
        foreach (string id in new[]{"save","saveAs","copy","print","preview","export"}) buttons[id].Visible=!showHome;
        RefreshWriterTools(tab,showHome);
        RefreshRibbonGroups(tab);
        arabicMenu.Visible=!showHome && tab!=null && !tab.ReadOnly;
        arabicMenu.Enabled=tab!=null && !tab.Busy && (tab.TextView!=null || (tab.Editor != null && !tab.Editor.IsDisconnected));
        arabicMenu.AccessibleName=L("Mo Arabic text tools");
        star.Visible=!showHome && tab!=null && tab.FilePath!=null;
        if (star.Available) {
            star.Checked = WorkspaceSettings.Paths("Favorites").Contains(tab.FilePath,StringComparer.OrdinalIgnoreCase);
            star.Text=star.Checked ? L("Unfavorite") : L("Favorite");
            WorkspaceText.Describe(star);
        }
        if (showHome && homeDirty) { BuildHome(); homeDirty=false; }
        RefreshWorkspaceView(showHome);
    }
    void NewHome() { homeDirty=true; RefreshUI(); }
    void SetWorkspaceLanguage(bool ar) {
        arabic=ar;
        foreach(var page in tabs.Pages) {
            if(page.ImageView!=null) page.ImageView.SetLanguage(ar);
            if(page.TextView!=null) page.TextView.SetLanguage(ar);
            if(page.PdfView!=null) page.PdfView.SetLanguage(ar);
        }
        WorkspaceSettings.Write("Language",ar ? "ar" : "en");
    }
    void OpenCredit() {
        try { launchPublisher(WorkspaceFooter.Publisher); }
        catch (System.ComponentModel.Win32Exception) { message.Text = L("Could not open the default browser."); }
    }

    WorkspaceFooter CreateFooter() { return new WorkspaceFooter(OpenCredit); }

    void StyleFooter(WorkspaceFooter footer) {
        footer.Apply(arabic ? RightToLeft.Yes : RightToLeft.No, workspaceRenderer, Card, Ink, AccentInk(Card));
    }

    void BuildHome()
    {
        home.SuspendLayout();
        homePaths.RemoveAll();
        while (home.Controls.Count > 0) home.Controls[0].Dispose();
        var stack=HomeStack();
        stack.Dock=DockStyle.Top;
        home.Controls.Add(stack);

        var hero=new TableLayoutPanel { Name="homeHero",Dock=DockStyle.Fill,AutoSize=true,BackColor=Card,
            ColumnCount=2,RowCount=1,Padding=new Padding(12,6,12,6) };
        hero.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        hero.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        stack.Controls.Add(hero);
        var introduction=HomeStack();
        hero.Controls.Add(introduction,0,0);
        var emblem=new Panel { Width=82,Height=72,Anchor=AnchorStyles.None };
        emblem.Paint+=delegate(object sender,PaintEventArgs e) {
            int size=Math.Min(emblem.Height,emblem.Width)-20;
            if(size<=0) return;
            var rect=new Rectangle((emblem.Width-size)/2,(emblem.Height-size)/2,size,size);
            using(var shape=WorkspaceStripRenderer.Rounded(rect,9))
            using(var brush=new SolidBrush(SelectionSurface)) e.Graphics.FillPath(brush,shape);
            var mark=Rectangle.Inflate(rect,-10,-10);
            if(mark.Width>0) e.Graphics.DrawIcon(Icon,mark);
        };
        hero.Controls.Add(emblem,1,0);
        AddHeading(introduction,L("Document workspace"),23);
        var quick=AddCardRow(introduction);
        var create=HomeCommand(quick,"new",L("Create a document"));
        create.BackColor=SelectionSurface;
        HomeCommand(quick,"open",L("Open…"));
        HomeCommand(quick,"findFile",L("Find a local file"));
        if(tabs.Pages.Count>0) {
            var back=HomeButton(L("Return to document"),false);
            back.Click+=async delegate { homeSelected=false; RefreshUI(); await FocusTab(Current); };
            quick.Controls.Add(back);
        }

        AddHeading(stack,L("Editors"),13);
        var editors=AddCardRow(stack);
        AddEditorCard(editors,"Mo Writer","DOCX · ODT",WorkspaceIcons.Kind.Document,Color.RoyalBlue,"blank",null);
        AddEditorCard(editors,"Mo Sheets","XLSX",WorkspaceIcons.Kind.Sheet,Color.SeaGreen,"sheet",null);
        AddEditorCard(editors,"Mo Slides","PPTX · ODP",WorkspaceIcons.Kind.Slide,Color.Sienna,"presentation",null);
        AddEditorCard(editors,"Mo PDF","PDF",WorkspaceIcons.Kind.Pdf,Color.Firebrick,null,L("PDF files")+"|*.pdf");
        AddEditorCard(editors,"Mo Image","PNG · JPG",WorkspaceIcons.Kind.Image,Color.Teal,null,L("Images")+"|*.png;*.jpg;*.jpeg");
        AddEditorCard(editors,"Mo Text","TXT",WorkspaceIcons.Kind.Document,Color.SlateBlue,"text",null);

        var lists=new TableLayoutPanel { AutoSize=true,Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=new Padding(0) };
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40));
        var recent=HomeStack();
        var favorites=HomeStack();
        lists.Controls.Add(recent,0,0); lists.Controls.Add(favorites,1,0);
        stack.Controls.Add(lists);
        AddHeading(recent,L("Recent files"),13);
        AddFiles(recent,"Recent",L("Files you open will appear here."));
        AddHeading(favorites,L("Start from a template"),13);
        var templates=AddCardRow(favorites);
        foreach (string key in new[]{"blank","minutes","budget","slides"}) {
            string template=key;
            var ext=NewDocumentExtension(template);
            bool sheet=CalcFormat(ext) || ext==".xltx" || ext==".ots" || ext==".csv" || ext==".tsv";
            var icon=sheet ? WorkspaceIcons.Kind.Sheet : ext==".pptx" ? WorkspaceIcons.Kind.Slide : WorkspaceIcons.Kind.Document;
            var accent=sheet ? Color.SeaGreen : ext==".pptx" ? Color.Sienna : Color.RoyalBlue;
            AddDashboardCard(templates,template,new TemplateButton(TemplateLabel(key),ext.Substring(1).ToUpperInvariant(),icon,
                HomeAccent(accent),Card,Ink,OutlineSurface,SelectionSurface),async delegate { await OpenDocument(null,template); });
        }
        AddHeading(favorites,L("Favorites"),13);
        AddFiles(favorites,"Favorites",L("Star an open document to keep it here."));

        AddHeading(stack,L("Local tools"),13);
        var utilities=AddCardRow(stack);
        var recover=HomeButton(L("Recover a document…"),false);
        recover.Click+=async delegate { await RestoreCopy(); };
        utilities.Controls.Add(recover);
        HomeCommand(utilities,"convert",L("Convert external file…"));
        var batch=HomeButton(L("Mo Batch…"),false);
        batch.Name="moBatch";
        batch.Click+=async delegate { await OpenBatch(); };
        utilities.Controls.Add(batch);
        var scan=HomeButton(L("Mo Scan…"),false);
        scan.Name="moScan";
        scan.Click+=async delegate { await OpenScan(); };
        utilities.Controls.Add(scan);
        var archiveTool=HomeButton(L("Mo Archive…"),false);
        archiveTool.Name="moArchive";
        archiveTool.Click+=async delegate { await OpenArchive(); };
        utilities.Controls.Add(archiveTool);
        var automation=HomeButton(L("Mo Automation…"),false);
        automation.Name="moAutomation";
        automation.Click+=async delegate { await OpenAutomation(); };
        utilities.Controls.Add(automation);
        var about=HomeButton(L("About MoDocs"),false);
        about.Name="about";
        about.Click+=delegate { ShowAbout(); };
        utilities.Controls.Add(about);
        home.ResumeLayout(true);
    }

    readonly ToolTip homePaths=new ToolTip();

    Color SelectionSurface { get { return highContrast ? SystemColors.Window : theme.Selection(dark); } }
    Color OutlineSurface { get { return highContrast ? SystemColors.WindowText : theme.Outline(dark); } }
    Color HomeAccent(Color accent) { return highContrast ? Ink : WorkspaceTheme.ReadableAccent(accent,Card); }

    static TableLayoutPanel HomeStack()
    {
        var stack=new TableLayoutPanel { Dock=DockStyle.Fill,AutoSize=true,ColumnCount=1,GrowStyle=TableLayoutPanelGrowStyle.AddRows };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        return stack;
    }

    static FlowLayoutPanel AddCardRow(TableLayoutPanel parent)
    {
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Fill,WrapContents=true,Margin=new Padding(0,0,0,5) };
        parent.Controls.Add(row);
        return row;
    }

    Button HomeCommand(Control parent,string action,string label)
    {
        var button=HomeButton(label,false);
        button.Name=action;
        button.Click+=async delegate { await Command(action); };
        parent.Controls.Add(button);
        return button;
    }

    void AddEditorCard(Control row,string name,string format,WorkspaceIcons.Kind icon,Color accent,string template,string filter)
    {
        var card=new DashboardButton(L(name),format,icon,HomeAccent(accent),Card,Ink,OutlineSurface,SelectionSurface);
        AddDashboardCard(row, name, card, async delegate {
            if (template!=null) await OpenDocument(null,template);
            else await PickDocuments(filter);
        });
    }

    static void AddDashboardCard(Control row,string name,DashboardButton card,EventHandler activate)
    {
        card.Name=name;
        card.Click+=activate;
        row.Controls.Add(card);
    }

    void ShowAbout()
    {
        using (var box=Dialog(L("About MoDocs"))) {
            box.Name="WorkspaceAbout";
            var layout=new FlowLayoutPanel { Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,Padding=new Padding(12) };
            layout.Controls.Add(new Label { Text="MoDocs",AutoSize=true });
            var logs=HomeButton(L("Export error log…"),false);
            logs.Click+=delegate { ExportErrorLog(); };
            layout.Controls.Add(logs);
            box.Controls.Add(layout);
            box.Controls.Add(CreateFooter());
            Colorize(box);
            box.ShowDialog(this);
        }
    }

    static bool PresentationFormat(string extension) { return extension==".pptx" || extension==".odp" || extension==".ppt"; }

    static string NewDocumentExtension(string template) {
        switch (template) {
            case "sheet": case "budget": return ".xlsx";
            case "presentation": case "slides": return ".pptx";
            case "odp": return ".odp";
            case "ppt": return ".ppt";
            case "text": return ".txt";
            case "odt": return ".odt";
            case "ods": return ".ods";
            case "xls": return ".xls";
            case "rtf": return ".rtf";
            case "doc": return ".doc";
            default: return ".docx";
        }
    }

    string TemplateLabel(string key) {
        switch(key) {
            case "odt": return L("OpenDocument Text (.odt)");
            case "rtf": return L("Rich Text Format (.rtf)");
            case "doc": return L("Word 97–2003 document (.doc)");
            case "sheet": return L("Spreadsheet (.xlsx)");
            case "ods": return L("OpenDocument Spreadsheet (.ods)");
            case "xls": return L("Excel 97–2003 workbook (.xls)");
            case "presentation": return L("Presentation (.pptx)");
            case "odp": return L("OpenDocument Presentation (.odp)");
            case "ppt": return L("PowerPoint 97–2003 presentation (.ppt)");
            case "text": return L("Plain text (.txt)");
            case "minutes": return L("Meeting notes");
            case "budget": return L("Expense sheet");
            case "slides": return L("Title slide");
            default: return L("Blank document");
        }
    }
    void AddHeading(TableLayoutPanel panel,string text,float size) {
        var font=new Font(Font.FontFamily,size,FontStyle.Bold);
        var label=new Label { Text=text,ForeColor=Ink,AutoSize=true,Margin=new Padding(4,10,4,6),Font=font };
        label.Disposed+=delegate { font.Dispose(); };
        panel.Controls.Add(label);
    }
    Button HomeButton(string text,bool tile) {
        var button=new Button {Text=text,AccessibleName=text,AutoSize=true,FlatStyle=FlatStyle.Flat,BackColor=Card,ForeColor=Ink,
            AutoSizeMode=AutoSizeMode.GrowAndShrink,Padding=new Padding(12,tile?14:5,12,tile?14:5),Margin=new Padding(3)};
        button.FlatAppearance.BorderColor=OutlineSurface;
        return button;
    }
    void AddFiles(TableLayoutPanel stack,string name,string hint) {
        var paths=WorkspaceSettings.Paths(name);
        if(paths.Length==0) { stack.Controls.Add(new Label {Text=hint,ForeColor=Ink,AutoSize=true,Margin=new Padding(5,3,5,8)}); return; }
        foreach(var path in paths.Take(4)) {
            string file=path;
            var item=new RecentFileButton(path,Card,Ink,OutlineSurface,SelectionSurface);
            homePaths.SetToolTip(item,file);
            item.Click+=async delegate { await OpenDocument(file); };
            stack.Controls.Add(item);
        }
        if(paths.Length>4) {
            var more=HomeButton(L("Show all files"),false);
            more.Click+=async delegate { await FindHomeFile(name); };
            stack.Controls.Add(more);
        }
    }

    async System.Threading.Tasks.Task FindHomeFile(string category=null) {
        var sources=category==null ? new[]{"Favorites","Recent"} : new[]{category};
        var items=sources.SelectMany(WorkspaceSettings.Paths).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path=>new KeyValuePair<string,string>(path,Path.GetFileName(path)+"   "+Path.GetDirectoryName(path))).ToList();
        string file=FindChoice(L("Find a local file"),L("Matching files"),items,"HomeFileSearch");
        if(file!=null) await OpenDocument(file);
    }
    void Settings()
    {
        using(var box=Dialog(L("Settings"))) {
            box.Name="WorkspaceSettings";
            var savedTheme=theme;
            string savedAppearance=appearance;
            var layout=new FlowLayoutPanel {Dock=DockStyle.Fill, FlowDirection=FlowDirection.TopDown,Padding=new Padding(14),WrapContents=false,AutoScroll=true};
            var palette=SettingsChoice("themePalette",L("Theme"),
                WorkspaceTheme.Choices.Select(choice => (object)L(choice.Name)).ToArray());
            string[] modes={"light","dark","auto"};
            var mode=SettingsChoice("theme",L("Appearance"),
                new object[]{L("Light"),L("Dark"),L("Automatic (system)")});
            palette.SelectedIndex=Array.IndexOf(WorkspaceTheme.Choices,savedTheme);
            mode.SelectedIndex=Array.IndexOf(modes,savedAppearance);
            var reset=HomeButton(L("Reset appearance"),false);reset.Name="resetTheme";
            var rtl=new CheckBox {Name="language",Text="العربية",Checked=arabic,AutoSize=true};
            var officeLanguage=new Label {Text=L("Close open Office tabs to apply the interface language to their native controls."),AutoSize=true,MaximumSize=new Size(360,0)};
            var remember=new CheckBox {Name="remember",Text=L("Remember recent paths on this PC"),Checked=WorkspaceSettings.Read("History","on")=="on",AutoSize=true};
            var saveTabs=new CheckBox {Name="saveTabs",Text=L("Remember workspace paths for manual restore"),Checked=rememberWorkspace,AutoSize=true};
            var clear=new CheckBox {Name="clearRecent",Text=L("Clear recent paths on save"),AutoSize=true};
            var memory = new ComboBox { Name="memoryMode", DropDownStyle=ComboBoxStyle.DropDownList, Width=330,
                AccessibleName=L("Office memory mode (next launch)") };
            memory.Items.AddRange(new object[] { L("Automatic (low on 4 GB or less)"),
                L("Low memory — shared Office engine"), L("Standard — isolated Office engines") });
            memory.SelectedIndex = memoryPreference == "low" ? 1 : memoryPreference == "standard" ? 2 : 0;
            var memoryLabel = new Label { Text=memory.AccessibleName, AutoSize=true };
            var ok=HomeButton(L("Apply"),false); ok.Name="apply"; ok.DialogResult=DialogResult.OK;
            var cancel=HomeButton(L("Cancel"),false);cancel.DialogResult=DialogResult.Cancel;
            var actions=new FlowLayoutPanel {AutoSize=true};
            actions.Controls.AddRange(new Control[]{ok,cancel});
            layout.Controls.AddRange(new Control[]{new Label {Text=palette.AccessibleName,AutoSize=true},palette,
                new Label {Text=mode.AccessibleName,AutoSize=true},mode,reset,rtl,officeLanguage,remember,saveTabs,clear,memoryLabel,memory,actions});
            box.Height = 550;
            box.Controls.Add(layout);
            box.Controls.Add(CreateFooter());
            box.AcceptButton=ok; box.CancelButton=cancel;Colorize(box);
            EventHandler preview=delegate {
                ApplyAppearance(WorkspaceTheme.Choices[palette.SelectedIndex],modes[mode.SelectedIndex]);
                Colorize(box);
            };
            palette.SelectedIndexChanged+=preview;
            mode.SelectedIndexChanged+=preview;
            reset.Click+=delegate {palette.SelectedIndex=0;mode.SelectedIndex=2;};
            if(box.ShowDialog(this)!=DialogResult.OK) {
                ApplyAppearance(savedTheme,savedAppearance);
                return;
            }
            memoryPreference = new[] { "auto", "low", "standard" }[memory.SelectedIndex];
            WorkspaceSettings.Write("MemoryMode", memoryPreference);
            SetWorkspaceLanguage(rtl.Checked);
            WorkspaceSettings.Write("ThemePalette",theme.Id);WorkspaceSettings.Write("Theme",appearance);
            WorkspaceSettings.Write("History",remember.Checked?"on":"off");if(clear.Checked) WorkspaceSettings.ClearRecent();
            rememberWorkspace=saveTabs.Checked;
            WorkspaceSettings.Write("RememberWorkspace",rememberWorkspace ? "on" : "off");
            if (!rememberWorkspace) {
                restoreEntries=new string[0];
                WorkspaceSettings.WritePaths("WorkspaceTabs",restoreEntries);
            }
            NewHome();
        }
    }

    ComboBox SettingsChoice(string id,string label,object[] choices) {
        var field=new ComboBox {Name=id,AccessibleName=label,DropDownStyle=ComboBoxStyle.DropDownList,Width=330};
        field.Items.AddRange(choices);
        return field;
    }

    internal void Colorize(Control control) {
        if (control is PictureBox) return;
        var footer=control as WorkspaceFooter;
        if (footer != null) {
            StyleFooter(footer);
            return;
        }
        var strip=control as ToolStrip;
        if (strip != null) {
            strip.Renderer=tools.Renderer;
            foreach (ToolStripItem item in strip.Items) {
                item.ForeColor=Ink;
                var field=item as ToolStripTextBox;
                if (field != null) field.BackColor=Card;
            }
        }
        var button=control as Button;
        if (button != null) {
            button.FlatStyle=FlatStyle.Flat;
            button.FlatAppearance.BorderColor=highContrast ? SystemColors.WindowText : theme.Outline(dark);
        }
        control.BackColor=button!=null || strip!=null || control is TextBoxBase || control is ComboBox || control is ListBox ? Card : Canvas;
        control.ForeColor=Ink;
        foreach (Control child in control.Controls) Colorize(child);
    }

    Form Dialog(string title) {
        var dialog=new Form { Text=title,Font=Font,StartPosition=FormStartPosition.Manual,
            BackColor=Canvas,ForeColor=Ink,RightToLeft=arabic?RightToLeft.Yes:RightToLeft.No,RightToLeftLayout=arabic,
            MinimizeBox=false,MaximizeBox=false,Size=new Size(460,300),ShowInTaskbar=false,
            AutoScaleMode=AutoScaleMode.Dpi,AutoScaleDimensions=new SizeF(96,96) };
        dialog.Load+=delegate {
            var area=Screen.FromControl(this).WorkingArea;
            int width=Math.Min(dialog.Width,area.Width),height=Math.Min(dialog.Height,area.Height);
            int left=Math.Max(area.Left,Math.Min(area.Right-width,Left+(Width-width)/2));
            int top=Math.Max(area.Top,Math.Min(area.Bottom-height,Top+(Height-height)/2));
            dialog.Bounds=new Rectangle(left,top,width,height);
        };
        return dialog;
    }

    internal DialogResult WorkspacePrompt(string name,string title,string question,string primary=null,string discard=null)
    {
        using(var box=Dialog(title)) {
            box.Name=name;
            box.FormBorderStyle=FormBorderStyle.FixedDialog;
            box.ClientSize=new Size(450,174);
            var layout=new TableLayoutPanel { Dock=DockStyle.Fill,Padding=new Padding(16),ColumnCount=1,RowCount=2 };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var text=new Label { Text=L(question),Dock=DockStyle.Fill,TextAlign=arabic ?
                ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft };
            layout.Controls.Add(text,0,0);
            var actions=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Fill,WrapContents=false };
            if(primary!=null) actions.Controls.Add(PromptButton("confirm",L(primary),DialogResult.Yes));
            if(discard!=null) actions.Controls.Add(PromptButton("discard",L(discard),DialogResult.No));
            var cancel=PromptButton("cancel",L(primary==null ? "Close" : "Cancel"),DialogResult.Cancel);
            actions.Controls.Add(cancel);
            layout.Controls.Add(actions,0,1);
            box.Controls.Add(layout);
            box.AcceptButton=box.CancelButton=cancel;
            box.Shown+=delegate { cancel.Focus(); };
            Colorize(box);
            return box.ShowDialog(this);
        }
    }

    Button PromptButton(string name,string label,DialogResult result)
    {
        var button=HomeButton(label,false);
        button.Name=name;
        button.DialogResult=result;
        return button;
    }

    async System.Threading.Tasks.Task FindTool() {
        var items=buttons.Where(x=>x.Value.Available && x.Value.Enabled)
            .Select(x=>new KeyValuePair<string,string>(x.Key,x.Value.Text)).ToList();
        items.Add(new KeyValuePair<string,string>("settings",settingsLink.Text));
        items.Add(new KeyValuePair<string,string>("home",homeLink.Text));
        if (home.Visible) items.Add(new KeyValuePair<string,string>("findFile",L("Find a local file")));
        if (!home.Visible && Current!=null && (!Current.Busy || Current.Opening))
            items.Add(new KeyValuePair<string,string>("close",TabLabel("closeTab")));
        if(arabicMenu.Available && arabicMenu.Enabled) items.Add(new KeyValuePair<string,string>("arabic","Mo Arabic · "+L("Text tools")));
        if(CanUseWriterTools(Current)) {
            items.Add(new KeyValuePair<string,string>("writerTable",L("Insert table…")));
            items.Add(new KeyValuePair<string,string>("writerComment",L("Add comment…")));
            items.Add(new KeyValuePair<string,string>("writerSpell",L("Check word spelling…")));
            if(WriterPackageFormat(Current)) items.Add(new KeyValuePair<string,string>("writerPicture",L("Insert picture…")));
        }
        if(star.Available) items.Add(new KeyValuePair<string,string>("star",star.Text));
        if(tabs.Pages.Count>0) items.Add(new KeyValuePair<string,string>("findTab",TabLabel("findTab")));
        if(recentlyClosed.Count>0) items.Add(new KeyValuePair<string,string>("reopenTab",TabLabel("reopenTab")));
        string action=FindChoice(findLink.Text,L("Matching commands"),items);
        if(action!=null) await Command(action);
        else await FocusTab(Current);
    }

    string FindChoice(string title,string matches,List<KeyValuePair<string,string>> items,string dialogName="CommandSearch") {
        string action=null;
        using(var box=Dialog(title)) {
            box.Name=dialogName;
            var field=new TextBox { Dock=DockStyle.Top,AccessibleName=title,BackColor=Card,ForeColor=Ink };
            var list=new ListBox {Dock=DockStyle.Fill,BackColor=Card,ForeColor=Ink,AccessibleName=matches,DisplayMember="Value"};
            EventHandler filter=delegate {list.Items.Clear();foreach(var item in items)
                if(item.Value.IndexOf(field.Text,StringComparison.CurrentCultureIgnoreCase)>=0) list.Items.Add(item);
                if(list.Items.Count>0)list.SelectedIndex=0;};
            field.TextChanged+=filter;filter(null,EventArgs.Empty);
            Action choose=delegate {if(list.SelectedItem!=null){action=((KeyValuePair<string,string>)list.SelectedItem).Key;box.Close();}};
            field.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Down){list.Focus();e.SuppressKeyPress=true;}};
            box.KeyPreview=true;
            box.KeyDown+=(s,e)=>{
                if(e.KeyCode==Keys.Escape) { e.SuppressKeyPress=true;box.Close(); }
                else if(e.KeyCode==Keys.Enter) { e.SuppressKeyPress=true;choose(); }
            };
            list.DoubleClick+=delegate {choose();};box.Controls.Add(list);box.Controls.Add(field);box.Shown+=delegate{field.Focus();};box.ShowDialog(this);
        }
        return action;
    }
}
