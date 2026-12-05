using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class Shell
{
    readonly ToolStripDropDownButton writerInsert=new ToolStripDropDownButton();
    readonly ToolStripDropDownButton writerPage=new ToolStripDropDownButton();
    readonly ToolStripDropDownButton writerStyles=new ToolStripDropDownButton();
    readonly ToolStripDropDownButton writerReview=new ToolStripDropDownButton();
    readonly ToolStripDropDownButton formattingMenu=new ToolStripDropDownButton { Name="formattingMenu" };
    static readonly string[][] WriterFormatGroups = {
        new[]{"cut", "Cut", "copy", "Copy", "paste", "Paste"},
        new[]{"bold", "Bold", "italic", "Italic", "underline", "Underline"},
        new[]{"undo", "Undo", "redo", "Redo"}
    };

    static readonly string[][] CalcFormatGroups = {
        new[]{"currency", "Currency format", "percent", "Percent", "wrap", "Wrap cell text"},
        new[]{"column_chart", "Insert column chart from selection", "sum_pivot", "Pivot sum by first column",
            "refresh_pivot", "Refresh selected pivot table"},
        new[]{"freeze", "Freeze rows and columns", "sheet_rtl", "Right-to-left sheet"},
        new[]{"sort_ascending", "Sort ascending below header", "sort_descending", "Sort descending below header", "autofilter", "Filter table with header"},
        new[]{"undo", "Undo", "redo", "Redo"}
    };

    static readonly string[][] SlideFormatGroups = {
        new[]{"insert_slide", "New slide", "duplicate_slide", "Duplicate slide", "delete_slide", "Delete slide"},
        new[]{"move_slide_up", "Move slide earlier", "move_slide_down", "Move slide later", "slide_sorter", "Slide sorter"},
        new[]{"slide_text_box", "Text box", "slide_picture", "Insert picture…", "slide_table", "Insert table…",
            "slide_rectangle", "Rectangle", "slide_ellipse", "Ellipse"},
        new[]{"slide_title_layout", "Title-only slide layout", "slide_blank_layout", "Blank slide layout",
            "slide_themes", "Master slides", "slide_transitions", "Slide transitions"},
        new[]{"normal_slides", "Normal slide view", "slide_notes", "Presenter notes", "slide_add_notes", "Add presenter notes…",
            "slide_show", "Start slideshow", "show_from_slide", "Start slideshow from current slide"},
        new[]{"undo", "Undo", "redo", "Redo"}
    };

    static bool CalcFormat(string extension) { return extension==".xlsx" || extension==".ods" || extension==".xls"; }
    static bool CalcDocument(DocumentTab tab) { return tab!=null && CalcFormat(tab.Extension); }
    static bool PresentationDocument(DocumentTab tab) { return tab!=null && PresentationFormat(tab.Extension); }

    static bool WriterFormat(string extension) {
        return extension==".docx" || extension==".odt" || extension==".rtf" || extension==".doc";
    }

    static bool WriterDocument(DocumentTab tab) { return tab!=null && WriterFormat(tab.Extension); }

    static bool WriterPackageFormat(DocumentTab tab) {
        return tab!=null && (tab.Extension==".odt" || tab.Extension==".docx");
    }

    bool CanUseWriterTools(DocumentTab tab) {
        return WriterDocument(tab) && CanFormat(tab);
    }

    bool CanFormat(DocumentTab tab) {
        return !homeSelected && (WriterDocument(tab) || CalcDocument(tab) || PresentationDocument(tab)) && !tab.ReadOnly && !tab.Busy &&
            tab.Editor!=null && !tab.Editor.IsDisconnected;
    }

    void InitWriterTools() {
        tools.Items.Insert(tools.Items.IndexOf(buttons["writerSearch"]),formattingMenu);
        tools.Items.Insert(tools.Items.IndexOf(buttons["writerSearch"]),writerInsert);
        tools.Items.Insert(tools.Items.IndexOf(buttons["writerSearch"]),writerPage);
        tools.Items.Insert(tools.Items.IndexOf(buttons["writerSearch"]),writerStyles);
        writerInsert.DropDown.Renderer=workspaceRenderer;
        writerPage.DropDown.Renderer=workspaceRenderer;
        writerStyles.DropDown.Renderer=workspaceRenderer;
        formattingMenu.DropDown.Renderer=workspaceRenderer;
        formattingMenu.DropDownOpening+=async delegate { await OpenFormatting(); };
        tools.Items.Insert(tools.Items.IndexOf(buttons["writerTrack"])+1,writerReview);
        writerReview.DropDown.Renderer=workspaceRenderer;
        writerReview.DropDownOpening+=delegate {
            while(writerReview.DropDownItems.Count>0) writerReview.DropDownItems[0].Dispose();
            foreach(var entry in new[] {new[]{"next",L("Next tracked change")},new[]{"previous",L("Previous tracked change")},
                new[]{"accept",L("Accept selected changes")},new[]{"reject",L("Reject selected changes")}}) {
                string action=entry[0];
                var item=new ToolStripMenuItem(entry[1]) {Name=action};
                item.Click+=async delegate {await ReviewWriterChanges(Current,action);};
                writerReview.DropDownItems.Add(item);
            }
        };
        writerInsert.DropDownOpening+=delegate {
            while(writerInsert.DropDownItems.Count>0) writerInsert.DropDownItems[0].Dispose();
            var table=new ToolStripMenuItem(L("Insert table…")) {Name="writerTable"};
            var comment=new ToolStripMenuItem(L("Add comment…")) {Name="writerComment"};
            table.Click+=async delegate {await Command("writerTable");};
            comment.Click+=async delegate {await Command("writerComment");};
            writerInsert.DropDownItems.AddRange(new ToolStripItem[]{table,comment});
            if(WriterPackageFormat(Current)) {
                var picture=new ToolStripMenuItem(L("Insert picture…")) {Name="writerPicture"};
                picture.Click+=async delegate {await Command("writerPicture");};
                writerInsert.DropDownItems.Insert(1,picture);
                var contents=new ToolStripMenuItem(L("Insert table of contents")) {Name="writerContents"};
                contents.Click+=async delegate {await InsertWriterContents(Current);};
                writerInsert.DropDownItems.Add(contents);
                var update=new ToolStripMenuItem(L("Update tables of contents"));
                update.Click+=async delegate {
                    var tab=Current;
                    if(!WriterPackageFormat(tab) || !CanUseWriterTools(tab)) return;
                    LastError=null;
                    await ExecuteWriterCommand(tab,new {cmd="writer_contents_update",tab=tab.Id});
                    await FocusTab(tab);
                };
                writerInsert.DropDownItems.Add(update);
            }
        };
        writerPage.DropDownOpening+=delegate {
            while(writerPage.DropDownItems.Count>0) writerPage.DropDownItems[0].Dispose();
            foreach(var entry in new[] {new[]{"portrait","Portrait"},new[]{"landscape","Landscape"},
                new[]{"header","Edit header"},new[]{"footer","Edit footer"}}) {
                string mode=entry[0];
                var item=new ToolStripMenuItem(L(entry[1])) {Name=mode};
                item.Click+=async delegate {await SetWriterPage(Current,mode,item.Text);};
                writerPage.DropDownItems.Add(item);
            }
            var margins=new ToolStripMenuItem(L("Margins…"));
            margins.Click+=async delegate {await EditWriterMargins(Current);};
            writerPage.DropDownItems.Add(margins);
        };
        writerStyles.DropDownOpening+=delegate {
            while(writerStyles.DropDownItems.Count>0) writerStyles.DropDownItems[0].Dispose();
            foreach(var entry in new[] {new[]{"body","Body text"},new[]{"title","Title"},
                new[]{"h1","Heading 1"},new[]{"h2","Heading 2"},new[]{"h3","Heading 3"}}) {
                string style=entry[0];
                var item=new ToolStripMenuItem(L(entry[1])) {Name=style};
                item.Click+=async delegate {
                    var tab=Current;
                    if(!CanUseWriterTools(tab)) return;
                    LastError=null;
                    await ExecuteWriterCommand(tab,new {cmd="writer_style",tab=tab.Id,style,undo_label=item.Text});
                    await FocusTab(tab);
                };
                writerStyles.DropDownItems.Add(item);
            }
        };
    }

    void RefreshWriterTools(DocumentTab tab,bool showHome) {
        writerStyles.Visible=writerPage.Visible=writerInsert.Visible=buttons["writerSearch"].Visible=!showHome && WriterDocument(tab);
        writerStyles.Enabled=writerPage.Enabled=writerInsert.Enabled=buttons["writerSearch"].Enabled=CanUseWriterTools(tab);
        bool calc=CalcDocument(tab), slides=PresentationDocument(tab);
        formattingMenu.Visible=!showHome && (WriterDocument(tab) || calc || slides);
        formattingMenu.Enabled=CanFormat(tab);
        formattingMenu.Name=calc ? "calcFormatting" : slides ? "slideFormatting" : "writerFormatting";
        formattingMenu.Text=formattingMenu.AccessibleName=L(calc ? "Sheet tools" : slides ? "Slide tools" : "Formatting");
        writerInsert.Text=writerInsert.AccessibleName=L("Insert");
        writerInsert.DropDown.RightToLeft=arabic ? RightToLeft.Yes : RightToLeft.No;
        writerPage.Text=writerPage.AccessibleName=L("Page layout");
        writerStyles.Text=writerStyles.AccessibleName=L("Paragraph styles");
        writerStyles.DropDown.RightToLeft=writerPage.DropDown.RightToLeft=writerInsert.DropDown.RightToLeft;
        formattingMenu.DropDown.RightToLeft=writerInsert.DropDown.RightToLeft;
        var tracking=buttons["writerTrack"];
        tracking.Text=tracking.AccessibleName=L("Track changes");
        tracking.Visible=!showHome && WriterPackageFormat(tab);
        tracking.Enabled=WriterPackageFormat(tab) && CanUseWriterTools(tab);
        tracking.Checked=tab!=null && tab.TrackingChanges;
        writerReview.Text=writerReview.AccessibleName=L("Review changes");
        writerReview.Available=tracking.Available;
        writerReview.Enabled=tracking.Enabled;
        writerReview.DropDown.RightToLeft=writerInsert.DropDown.RightToLeft;
        foreach (var item in new[]{writerInsert,writerPage,writerStyles,writerReview,formattingMenu})
            WorkspaceText.Describe(item);
    }

    async Task OpenFormatting()
    {
        var tab=Current;
        var items=formattingMenu.DropDownItems;
        while(items.Count>0) items[0].Dispose();
        if(tab==null || tab.ReadOnly || tab.Editor==null || tab.Editor.IsDisconnected) return;
        var commands=new Dictionary<string,ToolStripMenuItem>();
        bool calc=CalcDocument(tab), slides=PresentationDocument(tab);
        string commandName=calc ? "calc_format" : slides ? "slide_format" : "writer_format";
        foreach(var group in (calc ? CalcFormatGroups : slides ? SlideFormatGroups : WriterFormatGroups)) {
            if(items.Count>0) items.Add(new ToolStripSeparator());
            for(int i=0;i<group.Length;i+=2) {
                string action=group[i];
                string label=L(group[i+1]);
                var item=new ToolStripMenuItem(label) { Name=action,Enabled=false };
                WorkspaceText.Describe(item);
                item.Click+=async delegate {
                    if(Current!=tab || !CanFormat(tab)) return;
                    if(action=="slide_picture") {
                        await InsertOfficePicture(tab,"slide_picture");
                        return;
                    }
                    if(action=="slide_add_notes") {
                        await AddPresenterNotes(tab);
                        return;
                    }
                    await ExecuteEditorCommand(tab,new {cmd=commandName,tab=tab.Id,action,undo_label=label,sheet_label=L("Pivot summary")});
                    if(Current==tab && action!="slide_show" && action!="show_from_slide") await FocusTab(tab);
                };
                commands.Add(action,item);
                items.Add(item);
            }
        }
        try {
            while(Current==tab && tab.Busy && items.Contains(commands["undo"]))
                await Task.Delay(40);
            if(!CanFormat(tab) || Current!=tab || !items.Contains(commands["undo"])) return;
            var result=await tab.Editor.Call(new {cmd=commandName+"_state",tab=tab.Id});
            // An automatic recovery checkpoint may acquire Busy while this query is
            // in flight. Leaving the initial disabled items here stalls this menu.
            while(Current==tab && tab.Busy && items.Contains(commands["undo"]))
                await Task.Delay(40);
            if(Current!=tab || !CanFormat(tab) || !items.Contains(commands["undo"])) return;
            var states=(Dictionary<string,object>)result["states"];
            foreach(var command in commands) {
                var state=(Dictionary<string,object>)states[command.Key];
                command.Value.Enabled=(bool)state["enabled"];
                bool toggle=command.Key=="bold" || command.Key=="italic" || command.Key=="underline" || command.Key=="wrap" ||
                    command.Key=="freeze" || command.Key=="sheet_rtl" || command.Key=="autofilter" ||
                    command.Key=="normal_slides" || command.Key=="slide_notes" || command.Key=="slide_sorter";
                if(toggle && command.Value.Enabled)
                    command.Value.CheckState=state["checked"]==null ? CheckState.Indeterminate :
                        (bool)state["checked"] ? CheckState.Checked : CheckState.Unchecked;
            }
        } catch (Exception ex) {
            if (Current==tab && !tab.IsDisposed) Error(ex);
        }
    }

    async Task InsertWriterContents(DocumentTab tab) {
        if(!WriterPackageFormat(tab) || !CanUseWriterTools(tab)) return;
        LastError=null;
        await ExecuteWriterCommand(tab,new {cmd="writer_insert",tab=tab.Id,kind="contents",
            title=L("Table of contents"),undo_label=L("Insert table of contents")});
        await FocusTab(tab);
    }

    async Task CheckWriterWord(DocumentTab tab) {
        if(!CanUseWriterTools(tab)) return;
        tab.Busy=true;
        RefreshUI();
        Dictionary<string,object> result;
        try {result=await tab.Editor.Call(new {cmd="writer_spell",tab=tab.Id});}
        catch(Exception ex) {Error(ex);return;}
        finally {tab.Busy=false;RefreshUI();ShowLastError();}
        string state=(string)result["state"];
        string feedback=null;
        switch(state) {
            case "empty": feedback=L("Place the caret in a word.");break;
            case "dictionary": feedback=L("No spelling dictionary is available for this word.");break;
            case "valid": feedback=L("The dictionary recognizes this word.");break;
            case "missing": feedback=L("The dictionary has no suggestions.");break;
            case "suggestions":
                string word=(string)result["word"];
                var options=((System.Collections.IEnumerable)result["suggestions"]).Cast<string>()
                    .Distinct(StringComparer.Ordinal).Select(value=>new KeyValuePair<string,string>(value,value)).ToList();
                string replacement=FindChoice(String.Format(L("Spelling suggestions for {0}"),word),L("Spelling suggestions"),options,"WriterSpell");
                if(replacement!=null) {
                    var applied=await ExecuteWriterCommand(tab,new {cmd="writer_search",tab=tab.Id,
                        query=word,replacement,match_case=true,undo_label=L("Correct spelling")});
                    if(applied!=null && (string)applied["state"]=="changed")
                        feedback=L("Selection changed. Find the text again.");
                }
                break;
        }
        await FocusTab(tab);
        if(feedback!=null) message.Text=feedback;
    }

    async Task SetWriterPage(DocumentTab tab,string mode,string label) {
        if(!CanUseWriterTools(tab)) return;
        LastError=null;
        await ExecuteWriterCommand(tab,new {cmd="writer_page",tab=tab.Id,mode,undo_label=label});
        await FocusTab(tab);
    }

    async Task EditWriterMargins(DocumentTab tab) {
        if(!CanUseWriterTools(tab)) return;
        LastError=null;
        tab.Busy=true;
        RefreshUI();
        Dictionary<string,object> page;
        try {page=await tab.Editor.Call(new {cmd="writer_page",tab=tab.Id,mode="measure"});}
        catch(Exception ex) {Error(ex);return;}
        finally {tab.Busy=false;RefreshUI();ShowLastError();}
        decimal width=Convert.ToInt32(page["width"])/100m;
        decimal height=Convert.ToInt32(page["height"])/100m;
        using(var dialog=Dialog(L("Margins…"))) {
            dialog.Height=380;
            var left=MarginField(L("Left margin (mm)"),page["left"],width);
            var right=MarginField(L("Right margin (mm)"),page["right"],width);
            var top=MarginField(L("Top margin (mm)"),page["top"],height);
            var bottom=MarginField(L("Bottom margin (mm)"),page["bottom"],height);
            var fields=new List<Control>();
            foreach(var field in new[]{left,right,top,bottom}) {
                fields.Add(new Label {Text=field.AccessibleName,AutoSize=true});
                fields.Add(field);
            }
            var apply=HomeButton(L("Apply"),false);
            var feedback=new Label {AutoSize=true};
            fields.Add(feedback);
            Action update=delegate {
                apply.Enabled=Math.Min(Math.Min(left.Value,right.Value),Math.Min(top.Value,bottom.Value))>=0 &&
                    left.Value+right.Value<width && top.Value+bottom.Value<height;
                feedback.Text=apply.Enabled ? "" : L("Margins must leave room for text.");
            };
            foreach(var field in new[]{left,right,top,bottom}) field.ValueChanged+=delegate {update();};
            update();
            SetWriterPrompt(dialog,apply,fields.ToArray());
            if(dialog.ShowDialog(this)==DialogResult.OK) {
                await ExecuteWriterCommand(tab,new {cmd="writer_page",tab=tab.Id,mode="margins",style=page["style"],
                    left=(int)(left.Value*100),right=(int)(right.Value*100),top=(int)(top.Value*100),
                    bottom=(int)(bottom.Value*100),undo_label=L("Margins…")});
            }
        }
        await FocusTab(tab);
    }

    static NumericUpDown MarginField(string label,object raw,decimal extent) {
        decimal value=Convert.ToInt32(raw)/100m;
        return new NumericUpDown {AccessibleName=label,DecimalPlaces=2,Increment=0.5m,
            Minimum=Math.Min(0m,value),Maximum=Math.Max(extent,value),Value=value};
    }

    async Task TrackWriterChanges(DocumentTab tab) {
        if(!WriterPackageFormat(tab) || !CanUseWriterTools(tab)) return;
        tab.Busy=true;
        RefreshUI();
        try {
            var result=await tab.Editor.Call(new {cmd="writer_track",tab=tab.Id,enabled=!tab.TrackingChanges});
            tab.TrackingChanges=(bool)result["enabled"];
        } catch(Exception ex) {Error(ex);}
        finally {tab.Busy=false;RefreshUI();ShowLastError();}
        await FocusTab(tab);
    }

    async Task ReviewWriterChanges(DocumentTab tab,string action) {
        if(!WriterPackageFormat(tab) || !CanUseWriterTools(tab)) return;
        LastError=null;
        var result=await ExecuteWriterCommand(tab,new {cmd="writer_review",tab=tab.Id,action});
        await FocusTab(tab);
        if(result!=null && !(bool)result["applied"])
            message.Text=L("No tracked change at the current position.");
    }

    async Task InsertWriterPicture(DocumentTab tab) {
        if(!WriterPackageFormat(tab) || !CanUseWriterTools(tab)) return;
        await InsertOfficePicture(tab,"writer_picture");
    }

    async Task AddPresenterNotes(DocumentTab tab) {
        string label=L("Add presenter notes…");
        using(var box=Dialog(label)) {
            box.Name="PresenterNotes";
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(14),ColumnCount=1,RowCount=2};
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var field=new TextBox {Name="notes",AccessibleName=L("Presenter notes"),Multiline=true,Dock=DockStyle.Fill,
                MaxLength=4096,ScrollBars=ScrollBars.Vertical};
            var actions=new FlowLayoutPanel {Dock=DockStyle.Fill,AutoSize=true};
            var add=HomeButton(L("Insert"),false);
            add.Name="insert"; add.DialogResult=DialogResult.OK; add.Enabled=false;
            var cancel=HomeButton(L("Cancel"),false);
            cancel.DialogResult=DialogResult.Cancel;
            field.TextChanged+=delegate {add.Enabled=!String.IsNullOrWhiteSpace(field.Text);};
            actions.Controls.AddRange(new Control[]{cancel,add});
            layout.Controls.Add(field);
            layout.Controls.Add(actions);
            box.Controls.Add(layout);
            box.CancelButton=cancel;
            box.Shown+=delegate {field.Focus();};
            if(box.ShowDialog(this)==DialogResult.OK && Current==tab && CanFormat(tab))
                await ExecuteEditorCommand(tab,new {cmd="slide_add_notes",tab=tab.Id,
                    text=field.Text.Replace("\r\n","\n"),undo_label=label});
        }
        await FocusTab(tab);
    }

    async Task InsertOfficePicture(DocumentTab tab,string command) {
        string original;
        using(var picker=new OpenFileDialog {Title=L("Insert picture…"),Filter=L("PNG and JPEG images")+"|*.png;*.jpg;*.jpeg"}) {
            if(picker.ShowDialog(this)!=DialogResult.OK) return;
            original=picker.FileName;
        }
        string folder=null;
        tab.Busy=true;
        tab.Surface.Enabled=false;
        RefreshUI();
        try {
            folder=EditorBridge.PrivateFolder("modocs-picture-");
            string normalized=Path.Combine(folder,"picture.png");
            await Task.Run(delegate {
                using(var bitmap=ImageViewer.LoadBitmap(original,lowMemory)) bitmap.Save(normalized,ImageFormat.Png);
            });
            await tab.Editor.Call(new {cmd=command,tab=tab.Id,path=normalized,undo_label=L("Insert picture…")});
        } catch(Exception ex) {Error(ex);}
        finally {
            if(folder!=null) {
                try {Directory.Delete(folder,true);}
                catch(IOException ex) {RecordError(ex);}
                catch(UnauthorizedAccessException ex) {RecordError(ex);}
            }
            tab.Surface.Enabled=true;
            tab.Busy=false;
            RefreshUI();
            ShowLastError();
        }
        await FocusTab(tab);
    }

    async Task InsertWriterTable(DocumentTab tab) {
        if(!CanUseWriterTools(tab)) return;
        using(var dialog=Dialog(L("Insert table…"))) {
            dialog.Name="WriterTable";
            var rows=new NumericUpDown {Name="rows",Minimum=1,Maximum=100,Value=2,AccessibleName=L("Rows")};
            var columns=new NumericUpDown {Name="columns",Minimum=1,Maximum=20,Value=2,AccessibleName=L("Columns")};
            var insert=HomeButton(L("Insert"),false);
            insert.Name="confirm";
            SetWriterPrompt(dialog,insert,new Control[]{new Label {Text=rows.AccessibleName,AutoSize=true},rows,
                new Label {Text=columns.AccessibleName,AutoSize=true},columns});
            if(dialog.ShowDialog(this)==DialogResult.OK)
                await ExecuteWriterCommand(tab,new {cmd="writer_insert",tab=tab.Id,kind="table",rows=(int)rows.Value,
                    columns=(int)columns.Value,undo_label=L("Insert table…")});
        }
        await FocusTab(tab);
    }

    async Task AddWriterComment(DocumentTab tab) {
        if(!CanUseWriterTools(tab)) return;
        using(var dialog=Dialog(L("Add comment…"))) {
            dialog.Name="WriterComment";
            var field=new TextBox {Name="comment",Width=310,Height=78,Multiline=true,AcceptsReturn=true,MaxLength=2048,
                AccessibleName=L("Comment text")};
            var add=HomeButton(L("Add comment…"),false);
            add.Name="confirm";
            add.Enabled=false;
            field.TextChanged+=delegate {add.Enabled=!String.IsNullOrWhiteSpace(field.Text);};
            SetWriterPrompt(dialog,add,new Control[]{new Label {Text=field.AccessibleName,AutoSize=true},field});
            if(dialog.ShowDialog(this)==DialogResult.OK)
                await ExecuteWriterCommand(tab,new {cmd="writer_insert",tab=tab.Id,kind="comment",value=field.Text,
                    undo_label=L("Add comment…")});
        }
        await FocusTab(tab);
    }

    void SetWriterPrompt(Form dialog,Button confirm,Control[] fields) {
        var layout=new FlowLayoutPanel {Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,
            Padding=new Padding(14),WrapContents=false,AutoScroll=true};
        layout.Controls.AddRange(fields);
        var cancel=HomeButton(L("Cancel"),false);
        cancel.DialogResult=DialogResult.Cancel;
        confirm.DialogResult=DialogResult.OK;
        var actions=new FlowLayoutPanel {AutoSize=true};
        actions.Controls.AddRange(new Control[]{confirm,cancel});
        layout.Controls.Add(actions);
        dialog.Controls.Add(layout);
        dialog.AcceptButton=confirm;
        dialog.CancelButton=cancel;
        Colorize(dialog);
    }

    async Task<Dictionary<string,object>> ExecuteWriterCommand(DocumentTab tab,object request) {
        if(!CanUseWriterTools(tab)) return null;
        return await ExecuteEditorCommand(tab,request);
    }

    async Task<Dictionary<string,object>> ExecuteEditorCommand(DocumentTab tab,object request) {
        tab.Busy=true;
        RefreshUI();
        try {return await tab.Editor.Call(request);}
        catch(Exception ex) {Error(ex);return null;}
        finally {tab.Busy=false;RefreshUI();ShowLastError();}
    }

    async Task FindAndReplace(DocumentTab tab) {
        if(!CanUseWriterTools(tab)) return;
        using(var dialog=Dialog(L("Find and replace…"))) {
            dialog.Name="WriterSearch";
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(14),ColumnCount=1,AutoScroll=true};
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            var query=new TextBox {Name="query",Dock=DockStyle.Top,MaxLength=512,AccessibleName=L("Find text")};
            var replacement=new TextBox {Name="replacement",Dock=DockStyle.Top,MaxLength=1024,AccessibleName=L("Replace with")};
            var matchCase=new CheckBox {Name="matchCase",AutoSize=true,Text=L("Match case")};
            var feedback=new Label {Name="feedback",AutoSize=true,MinimumSize=new Size(0,22),AccessibleRole=AccessibleRole.StatusBar};
            var find=HomeButton(L("Find next"),false);
            find.Name="find";
            var replace=HomeButton(L("Replace selection"),false);
            replace.Name="replace";
            var close=HomeButton(L("Close"),false);
            close.Name="close";
            close.DialogResult=DialogResult.Cancel;
            dialog.AcceptButton=find;
            dialog.CancelButton=close;
            var actions=new FlowLayoutPanel {Dock=DockStyle.Top,AutoSize=true};
            actions.Controls.AddRange(new Control[]{find,replace,close});
            layout.Controls.AddRange(new Control[]{new Label {Text=query.AccessibleName,AutoSize=true},query,
                new Label {Text=replacement.AccessibleName,AutoSize=true},replacement,matchCase,actions,feedback});
            dialog.Controls.Add(layout);
            Colorize(dialog);

            bool busy=false,match=false;
            Action update=delegate {
                find.Enabled=!busy && query.TextLength>0;
                replace.Enabled=find.Enabled && match;
                query.Enabled=replacement.Enabled=matchCase.Enabled=close.Enabled=!busy;
            };
            Func<bool,Task> execute=async replacing=> {
                if(busy || !CanUseWriterTools(tab) || query.TextLength==0) return;
                busy=tab.Busy=true;
                update();
                try {
                    var result=await tab.Editor.Call(new {cmd="writer_search",tab=tab.Id,query=query.Text,
                        replacement=replacing ? replacement.Text : null,match_case=matchCase.Checked,undo_label=replace.Text});
                    string state=(string)result["state"];
                    match=state=="found";
                    feedback.Text=match ? L("Match selected.") : state=="replaced" ? L("Selection replaced.") :
                        state=="changed" ? L("Selection changed. Find the text again.") : L("Text not found.");
                } catch(Exception ex) {
                    match=false;
                    Error(ex);
                    feedback.Text=message.Text;
                } finally {
                    busy=tab.Busy=false;
                    update();
                    RefreshUI();
                }
            };
            query.TextChanged+=delegate {match=false;feedback.Text="";update();};
            matchCase.CheckedChanged+=delegate {match=false;feedback.Text="";update();};
            find.Click+=async delegate {await execute(false);};
            replace.Click+=async delegate {await execute(true);};
            dialog.FormClosing+=delegate(object sender,FormClosingEventArgs e) {if(busy) e.Cancel=true;};
            dialog.ActiveControl=query;
            update();
            dialog.ShowDialog(this);
        }
        await FocusTab(tab);
    }
}
