using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

internal sealed class DocumentTabButton : ToolStripButton { }

internal sealed class DocumentTabStrip : ToolStrip { }

internal sealed class DocumentTabHeader : ToolStripControlHost
{
    internal readonly DocumentTabButton Label = new DocumentTabButton {
        AccessibleRole=AccessibleRole.PageTab,AutoToolTip=true,AutoSize=false,Margin=Padding.Empty
    };
    internal readonly ToolStripButton Close = new ToolStripButton("×") {
        Name="closeDocumentTab",AccessibleRole=AccessibleRole.PushButton,AutoSize=false,AutoToolTip=false,
        DisplayStyle=ToolStripItemDisplayStyle.Text,Margin=Padding.Empty
    };

    internal ToolStrip Strip { get { return (ToolStrip)Control; } }

    internal DocumentTabHeader(DocumentTab page) : base(new DocumentTabStrip {
        GripStyle=ToolStripGripStyle.Hidden,CanOverflow=false,AllowDrop=true,AutoSize=false,
        LayoutStyle=ToolStripLayoutStyle.HorizontalStackWithOverflow,Padding=Padding.Empty,TabStop=true
    }) {
        Tag=page;
        Margin=new Padding(2);
        Padding=Padding.Empty;
        AutoSize=false;
        Overflow=ToolStripItemOverflow.Never;
        Strip.Items.AddRange(new ToolStripItem[] { Label,Close });
    }

    protected override void Dispose(bool disposing) {
        var image=disposing ? Label.Image : null;
        // Unparenting the hosted strip can repaint it synchronously. Remove
        // the image from the label while the bitmap is still valid.
        if(image!=null) Label.Image=null;
        try { base.Dispose(disposing); }
        finally { if(image!=null) image.Dispose(); }
    }
}

// Keep each embedded HWND under a stable parent while mirroring the separate
// navigation strip. Changing the RTL layout of a native TabControl recreates it.
internal sealed class DocumentHost : Panel
{
    internal readonly List<DocumentTab> Pages = new List<DocumentTab>();
    readonly Panel content = new Panel { Dock = DockStyle.Fill };
    readonly ToolStrip nav = new ToolStrip { Dock=DockStyle.Top,GripStyle=ToolStripGripStyle.Hidden,
        AccessibleRole=AccessibleRole.PageTabList,TabStop=true,AllowDrop=true,CanOverflow=false,
        Padding=new Padding(5,3,5,3) };
    readonly Dictionary<DocumentTab,DocumentTabHeader> headers = new Dictionary<DocumentTab,DocumentTabHeader>();
    readonly HashSet<DocumentTab> pinned = new HashSet<DocumentTab>();
    Color tabSurface = SystemColors.Control;
    Color tabInk = SystemColors.ControlText;
    bool systemContrast = SystemInformation.HighContrast;
    DocumentTab dragTab, draggingPage;
    Point dragOrigin;
    internal event EventHandler SelectionChanged;
    internal event Action<DocumentTab,Point> TabMenuRequested;
    internal event Action<DocumentTab> CloseRequested;
    internal event Action<string[]> FilesDropped;
    internal DocumentTab Selected { get; private set; }
    internal DocumentHost() {
        Dock=DockStyle.Fill;
        nav.Renderer=new WorkspaceStripRenderer();
        Controls.Add(content);Controls.Add(nav);
        nav.SizeChanged+=delegate { SizeHeaders(); };
        nav.DragEnter+=CheckDrop;
        nav.DragOver+=CheckDrop;
        nav.DragDrop+=DropTab;
    }
    internal void AddSidePanels(Panel navigation,Panel properties) {
        Controls.Add(navigation);Controls.Add(properties);
    }
    internal void ShowTabStrip(bool visible) { nav.Visible=visible; }
    internal int VerticalTabWidth { get { return nav.Visible && nav.Dock!=DockStyle.Top ? nav.Width : 0; } }
    internal void SetStripRenderer(ToolStripRenderer renderer) { nav.Renderer=renderer; }
    internal void Add(DocumentTab page) {
        Pages.Add(page);page.Dock=DockStyle.Fill;content.Controls.Add(page);
        var header=new DocumentTabHeader(page);
        var button=header.Label;
        header.Strip.Renderer=nav.Renderer;
        header.Strip.DragEnter+=CheckDrop;
        header.Strip.DragOver+=CheckDrop;
        header.Strip.DragDrop+=DropTab;
        header.Close.Click+=delegate { RequestClose(page); };
        SetFileIcon(button,page.Extension);
        button.Click+=delegate {SelectPage(page);};
        button.MouseDown+=(sender,e)=>{
            if (e.Button!=MouseButtons.Left) return;
            dragTab=page;dragOrigin=Cursor.Position;
        };
        button.MouseUp+=(sender,e)=>{
            dragTab=null;
            if(e.Button==MouseButtons.Right && TabMenuRequested!=null) TabMenuRequested(page,Cursor.Position);
            if(e.Button==MouseButtons.Middle) RequestClose(page);
        };
        button.MouseMove+=(sender,e)=>{
            if (dragTab!=page || e.Button!=MouseButtons.Left) return;
            var size=SystemInformation.DragSize;
            var threshold=new Rectangle(dragOrigin.X-size.Width/2,dragOrigin.Y-size.Height/2,size.Width,size.Height);
            if(threshold.Contains(Cursor.Position)) return;
            dragTab=null;
            // Keep internal drag identity in the owning host. Native drag data never carries document paths or objects.
            draggingPage=page;
            try { nav.DoDragDrop(String.Empty,DragDropEffects.Move); }
            finally { draggingPage=null; }
        };
        headers.Add(page,header);nav.Items.Insert(Pages.Count-1,header);
        SelectPage(page);
    }
    internal void Remove(DocumentTab page) {
        int index=Pages.IndexOf(page);
        Pages.Remove(page);content.Controls.Remove(page);
        pinned.Remove(page);
        var header=headers[page];
        header.Dispose();headers.Remove(page);
        if(Selected==page) SelectPage(Pages.Count==0?null:Pages[Math.Min(index,Pages.Count-1)]);
    }
    internal void SelectPage(DocumentTab page) {
        if(Selected==page) return;
        Selected=page;
        foreach(var pair in headers) {
            pair.Value.Label.Checked=pair.Key==page;
            pair.Key.Visible=pair.Key==page;
        }
        if(page!=null) page.BringToFront();
        if(SelectionChanged!=null) SelectionChanged(this,EventArgs.Empty);
    }

    void RequestClose(DocumentTab page)
    {
        if (page!=null && (!page.Busy || page.Opening) && CloseRequested!=null) CloseRequested(page);
    }

    void SetFileIcon(ToolStripButton button,string extension) {
        WorkspaceIcons.Kind icon;
        Color accent;
        switch (extension) {
            case ".xlsx": case ".xls": case ".ods": icon=WorkspaceIcons.Kind.Sheet; accent=Color.SeaGreen; break;
            case ".pptx": case ".odp": case ".ppt": icon=WorkspaceIcons.Kind.Slide; accent=Color.Sienna; break;
            case ".pdf": icon=WorkspaceIcons.Kind.Pdf; accent=Color.Firebrick; break;
            case ".png": case ".jpg": case ".jpeg": icon=WorkspaceIcons.Kind.Image; accent=Color.Teal; break;
            default: icon=WorkspaceIcons.Kind.Document; accent=Color.RoyalBlue; break;
        }
        WorkspaceIcons.Set(button, icon, systemContrast ? tabInk : WorkspaceTheme.ReadableAccent(accent, tabSurface));
    }

    void CheckDrop(object sender,DragEventArgs e) {
        var page=draggingPage;
        e.Effect=page!=null && headers.ContainsKey(page) ? DragDropEffects.Move :
            e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    void DropTab(object sender,DragEventArgs e) {
        var page=draggingPage;
        if (page==null || !headers.ContainsKey(page)) {
            var files=e.Data.GetData(DataFormats.FileDrop) as string[];
            if(files!=null && FilesDropped!=null) FilesDropped(files);
            return;
        }
        var point=nav.PointToClient(new Point(e.X,e.Y));
        var target=nav.GetItemAt(point);
        foreach(var pair in headers) {
            if(pair.Value!=target || IsPinned(page)!=IsPinned(pair.Key)) continue;
            bool before=nav.Dock==DockStyle.Top ? point.X<target.Bounds.Left+target.Width/2 : point.Y<target.Bounds.Top+target.Height/2;
            if(nav.Dock==DockStyle.Top && nav.RightToLeft==RightToLeft.Yes) before=!before;
            int placement=Pages.IndexOf(pair.Key)+(before ? 0 : 1);
            if(Pages.IndexOf(page)<placement) placement--;
            MovePage(page,placement);
            break;
        }
    }

    internal bool IsPinned(DocumentTab page) { return pinned.Contains(page); }

    internal void TogglePin(DocumentTab page) {
        if (!headers.ContainsKey(page)) return;
        if (pinned.Remove(page)) MovePage(page,pinned.Count);
        else { pinned.Add(page);MovePage(page,pinned.Count-1); }
    }

    void MovePage(DocumentTab page,int destination) {
        int index=Pages.IndexOf(page);
        if (index<0 || destination<0 || destination>=Pages.Count || destination==index ||
            IsPinned(page)!=(destination<pinned.Count)) return;
        Pages.RemoveAt(index);Pages.Insert(destination,page);
        var header=headers[page];
        nav.Items.Remove(header);nav.Items.Insert(destination,header);
    }

    internal void UpdateHeaders(RightToLeft dir, Color surface, Color ink, Color selectionInk,
        string title, bool vertical, string pinnedLabel, string dirtyLabel, string closeFormat) {
        bool contrast = SystemInformation.HighContrast;
        bool redrawIcons = surface != tabSurface || ink != tabInk || contrast != systemContrast;
        tabSurface=surface; tabInk=ink; systemContrast=contrast;
        nav.SuspendLayout();
        try {
            nav.RightToLeft=dir;nav.BackColor=surface;nav.ForeColor=ink;nav.AccessibleName=title;
            nav.Dock=vertical ? dir==RightToLeft.Yes ? DockStyle.Right : DockStyle.Left : DockStyle.Top;
            nav.LayoutStyle=vertical ? ToolStripLayoutStyle.VerticalStackWithOverflow : ToolStripLayoutStyle.HorizontalStackWithOverflow;
            nav.AutoSize=!vertical;
            if (vertical) nav.Width=(int)Math.Round(164*nav.DeviceDpi/96f);
            foreach (var pair in headers) {
                var page=pair.Key;
                var header=pair.Value;
                var label=header.Label;
                label.Text=(pinned.Contains(page) ? "● " : "")+page.Text;
                label.ForeColor=ink;
                label.TextAlign=dir==RightToLeft.Yes ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft;
                label.AccessibleName=(pinned.Contains(page) ? pinnedLabel+": " : "")+page.Title+
                    (page.Dirty ? ", "+dirtyLabel : "");
                label.ToolTipText=page.FilePath==null ? page.Title : page.Title+Environment.NewLine+page.FilePath;
                if (redrawIcons) SetFileIcon(label,page.Extension);
                header.Strip.RightToLeft=dir;
                header.Strip.BackColor=surface;
                header.Close.ForeColor=page==Selected ? selectionInk : ink;
                header.Close.Enabled=!page.Busy || page.Opening;
                string close=String.Format(closeFormat,page.Title);
                header.Close.AccessibleName=header.Close.AccessibleDescription=header.Close.ToolTipText=close;
                header.Strip.Invalidate();
            }
            SizeHeaders();
        } finally {
            nav.ResumeLayout(true);
        }
    }

    void SizeHeaders() {
        if (headers.Count==0 || nav.ClientSize.Width<=0) return;
        float scale=nav.DeviceDpi/96f;
        int height=(int)Math.Round(32*scale);
        int closeWidth=(int)Math.Round(27*scale);
        bool vertical=nav.Dock!=DockStyle.Top;
        int available=nav.ClientSize.Width-nav.Padding.Horizontal;
        if (!vertical) available/=headers.Count;
        foreach (var header in headers.Values) {
            int preferred=TextRenderer.MeasureText(header.Label.Text,nav.Font).Width+(int)(35*scale)+closeWidth;
            int desired=Math.Min((int)(227*scale),Math.Max((int)(135*scale),preferred));
            int width=Math.Max(closeWidth+16,Math.Min(vertical ? available : desired,available-header.Margin.Horizontal));
            header.Size=new Size(width,height);
            header.Label.Size=new Size(width-closeWidth,height);
            header.Close.Size=new Size(closeWidth,height);
        }
    }

}
