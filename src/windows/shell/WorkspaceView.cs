using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed partial class Shell
{
    readonly ToolStripDropDownButton viewLink = new ToolStripDropDownButton();
    readonly Panel navigator = new Panel { Dock=DockStyle.Left,Width=170,Padding=new Padding(8) };
    readonly Panel properties = new Panel { Dock=DockStyle.Right,Width=205,Padding=new Padding(8) };
    readonly ListBox navigationList = new ListBox { Dock=DockStyle.Fill,DisplayMember="Text" };
    readonly TextBox propertiesPath = new TextBox { Dock=DockStyle.Top,ReadOnly=true,TabStop=true,RightToLeft=RightToLeft.No };
    readonly Label propertiesName = new Label { Dock=DockStyle.Top,AutoEllipsis=true,Height=30 };
    readonly Label propertiesState = new Label { Dock=DockStyle.Top,AutoEllipsis=true,Height=28 };
    readonly ToolStripSeparator editingGroup = new ToolStripSeparator();
    readonly ToolStripSeparator outputGroup = new ToolStripSeparator();
    readonly ToolStripSeparator utilityGroup = new ToolStripSeparator();
    bool compactRibbon, showNavigation, showProperties, propertiesFirst, distractionFree, fullScreen, updatingNavigator;
    int normalStyle;
    Rectangle normalBounds;
    FormWindowState previousWindowState;

    [DllImport("user32.dll", EntryPoint="GetWindowLongW")]
    static extern int GetWorkspaceWindowStyle(IntPtr window,int request);
    [DllImport("user32.dll", EntryPoint="SetWindowLongW")]
    static extern int SetWorkspaceWindowStyle(IntPtr window,int request,int style);

    void InstallWorkspaceLayout()
    {
        // The chrome can recreate WinForms handles when switching direction.
        // Explicit rows keep the document host out of the chrome's hit area.
        var layout=new TableLayoutPanel {
            Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,GrowStyle=TableLayoutPanelGrowStyle.FixedSize,
            Margin=Padding.Empty,Padding=Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var body=new Panel { Dock=DockStyle.Fill,Margin=Padding.Empty };
        body.Controls.Add(tabs);
        body.Controls.Add(home);
        header.Margin=tools.Margin=status.Margin=Padding.Empty;
        header.Dock=tools.Dock=status.Dock=DockStyle.Fill;
        layout.Controls.Add(header,0,0);
        layout.Controls.Add(tools,0,1);
        layout.Controls.Add(body,0,2);
        layout.Controls.Add(status,0,3);
        Controls.Add(layout);
    }

    void InitWorkspaceView()
    {
        compactRibbon=WorkspaceSettings.Read("CompactRibbon","off")=="on";
        showNavigation=WorkspaceSettings.Read("NavigationPanel","off")=="on";
        showProperties=WorkspaceSettings.Read("PropertiesPanel","off")=="on";
        header.Items.Add(viewLink);
        navigator.AccessibleRole=properties.AccessibleRole=AccessibleRole.Pane;
        navigator.Controls.Add(navigationList);
        properties.Controls.Add(propertiesState);
        properties.Controls.Add(propertiesPath);
        properties.Controls.Add(propertiesName);
        tabs.AddSidePanels(navigator,properties);
        tabs.SizeChanged+=delegate { LayoutWorkspacePanels(); };
        navigator.VisibleChanged+=delegate {
            if(navigator.Visible) { UpdateNavigator();Colorize(navigator); }
        };
        properties.VisibleChanged+=delegate { if(properties.Visible) Colorize(properties); };
        navigationList.SelectedIndexChanged+=delegate {
            var selected=navigationList.SelectedItem as DocumentTab;
            if(!updatingNavigator && selected!=null) tabs.SelectPage(selected);
        };
        viewLink.DropDownOpening+=delegate {
            while(viewLink.DropDownItems.Count!=0) viewLink.DropDownItems[0].Dispose();
            AddViewAction("compactRibbon",L("Compact ribbon"),compactRibbon);
            AddViewAction("navigationPanel",L("Navigation panel"),navigator.Visible);
            AddViewAction("propertiesPanel",L("Document properties"),properties.Visible);
            AddViewAction("fullScreen",L("Full screen"),fullScreen,"Ctrl+Alt+Shift+F11");
            AddViewAction("distractionFree",L("Distraction-free editing"),distractionFree,"Ctrl+Alt+Shift+F12");
        };
    }

    void AddViewAction(string id,string title,bool active,string shortcut="") {
        var item=new ToolStripMenuItem(title) { Name=id,AccessibleName=title,Checked=active,ShortcutKeyDisplayString=shortcut };
        item.Click+=delegate { WorkspaceViewCommand(id); };
        viewLink.DropDownItems.Add(item);
    }

    internal void WorkspaceViewCommand(string id)
    {
        switch(id) {
            case "compactRibbon":compactRibbon=ToggleViewPreference("CompactRibbon",compactRibbon);break;
            case "navigationPanel":
                propertiesFirst=false;
                showNavigation=ToggleViewPreference("NavigationPanel",navigator.Visible);
                break;
            case "propertiesPanel":
                propertiesFirst=true;
                showProperties=ToggleViewPreference("PropertiesPanel",properties.Visible);
                break;
            case "fullScreen":ToggleFullScreen();break;
            case "distractionFree":
                if(Current==null) return;
                homeSelected=false;
                distractionFree=!distractionFree;
                break;
        }
        RefreshUI();
    }

    static bool ToggleViewPreference(string key,bool previous) {
        WorkspaceSettings.Write(key,previous ? "off" : "on");
        return !previous;
    }

    void GroupWorkspaceCommands()
    {
        tools.Items.Insert(tools.Items.IndexOf(formattingMenu),editingGroup);
        tools.Items.Insert(tools.Items.IndexOf(buttons["print"]),outputGroup);
        tools.Items.Insert(tools.Items.IndexOf(buttons["convert"]),utilityGroup);
    }

    void RefreshRibbonGroups(DocumentTab tab)
    {
        editingGroup.Available=(WriterDocument(tab) || CalcDocument(tab)) && !homeSelected;
        outputGroup.Available=utilityGroup.Available=tab!=null && !homeSelected;
    }

    void ToggleFullScreen()
    {
        const int styleIndex=-16;
        const int windowFrame=0x00CF0000;
        const uint frameChanged=0x0020, noActivate=0x0010, noZOrder=0x0004;
        if(!fullScreen) {
            previousWindowState=WindowState;
            normalBounds=previousWindowState==FormWindowState.Maximized ? RestoreBounds : Bounds;
            var monitor=Screen.FromHandle(Handle).Bounds;
            WindowState=FormWindowState.Normal;
            normalStyle=GetWorkspaceWindowStyle(Handle,styleIndex);
            SetWorkspaceWindowStyle(Handle,styleIndex,normalStyle & ~windowFrame);
            SetWindowPos(Handle,IntPtr.Zero,monitor.X,monitor.Y,monitor.Width,monitor.Height,frameChanged | noActivate | noZOrder);
        } else {
            SetWorkspaceWindowStyle(Handle,styleIndex,normalStyle);
            SetWindowPos(Handle,IntPtr.Zero,normalBounds.X,normalBounds.Y,normalBounds.Width,normalBounds.Height,frameChanged | noActivate | noZOrder);
            WindowState=previousWindowState;
        }
        fullScreen=!fullScreen;
    }

    void RefreshWorkspaceView(bool showHome)
    {
        viewLink.Text=L("View");
        WorkspaceText.Describe(viewLink);
        bool showChrome=!distractionFree || showHome;
        header.Visible=showChrome;
        tools.Visible=showChrome && !showHome;
        tabs.ShowTabStrip(showChrome);
        tools.Padding=compactRibbon ? new Padding(5,1,5,1) : new Padding(9,5,9,5);
        foreach(ToolStripItem item in tools.Items)
            if(item is ToolStripButton && item.Image!=null) item.DisplayStyle=compactRibbon ? ToolStripItemDisplayStyle.Image : ToolStripItemDisplayStyle.ImageAndText;
        navigator.Dock=arabic ? DockStyle.Right : DockStyle.Left;
        properties.Dock=arabic ? DockStyle.Left : DockStyle.Right;
        navigator.RightToLeft=properties.RightToLeft=arabic ? RightToLeft.Yes : RightToLeft.No;
        navigationList.AccessibleName=navigator.AccessibleName=L("Open document navigation");
        properties.AccessibleName=L("Document properties");
        propertiesPath.AccessibleName=L("Document path");
        LayoutWorkspacePanels();
        if(navigator.Visible) UpdateNavigator();
        var tab=Current;
        if(tab!=null) {
            propertiesName.Text=tab.Title;
            propertiesPath.Text=tab.FilePath??L("Unsaved document");
            propertiesState.Text=tab.Extension.TrimStart('.').ToUpperInvariant()+" · "+(tab.Dirty ? L("Unsaved changes") :
                tab.ReadOnly && tab.PdfView == null ? L("View only") : L("Editable"));
        }
        foreach(var panel in new[]{navigator,properties}) if(panel.Visible) Colorize(panel);
    }

    void LayoutWorkspacePanels()
    {
        // Keep the native viewport usable at narrow widths. Preferences still
        // apply when room returns, and the last requested pane takes priority.
        bool editing=Current!=null && !homeSelected && !distractionFree;
        int viewport=(int)Math.Ceiling(230*CurrentAutoScaleDimensions.Width/96);
        int remaining=tabs.ClientSize.Width-tabs.VerticalTabWidth-viewport;
        bool showNav=editing && showNavigation && navigator.Width<=remaining;
        bool showDetails=editing && showProperties && properties.Width<=remaining;
        if(showNav && showDetails && navigator.Width+properties.Width>remaining) {
            showNav=!propertiesFirst;
            showDetails=propertiesFirst;
        }
        navigator.Visible=showNav;
        properties.Visible=showDetails;
    }

    void UpdateNavigator()
    {
        updatingNavigator=true;
        navigationList.BeginUpdate();
        try {
            navigationList.Items.Clear();
            foreach(var tab in tabs.Pages) navigationList.Items.Add(tab);
            navigationList.SelectedItem=Current;
        } finally { navigationList.EndUpdate();updatingNavigator=false; }
    }
}
