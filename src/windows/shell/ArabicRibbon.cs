using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class Shell
{
    internal readonly ToolStripDropDownButton arabicMenu = new ToolStripDropDownButton("Mo Arabic");
    static readonly string[][] ArabicGroups = {
        new[]{"َ|Fatha","ُ|Damma","ِ|Kasra","ْ|Sukun","ّ|Shadda",
            "ً|Fathatan","ٌ|Dammatan","ٍ|Kasratan","ٰ|Dagger alif"},
        new[]{"أ|Alif with hamza above","إ|Alif with hamza below","آ|Alif madda",
            "ؤ|Waw with hamza","ئ|Ya with hamza","ء|Hamza","ٱ|Alif wasla","ى|Alif maqsura","ة|Ta marbuta"},
        new[]{"،|Comma","؛|Semicolon","؟|Question mark","«|Opening quotation","»|Closing quotation",
            "٪|Percent","٫|Decimal separator","٬|Thousands separator"}
    };
    void InitArabic() {
        tools.Items.Insert(tools.Items.IndexOf(star),arabicMenu);
        arabicMenu.DropDownOpening+=delegate {BuildArabicMenu();};
    }
    void BuildArabicMenu() {
        while(arabicMenu.DropDownItems.Count>0) arabicMenu.DropDownItems[0].Dispose();
        for(int i=0;i<ArabicGroups.Length;i++) {
            string label=L(new[]{"Diacritics","Letters","Punctuation"}[i]);
            var group=new ToolStripMenuItem(label) {Name=new[]{"diacritics","letters","punctuation"}[i],AccessibleName=label};
            foreach(string entry in ArabicGroups[i]) {
                string[] parts=entry.Split('|');string value=parts[0];
                string name=L(parts[1]);
                var item=new ToolStripMenuItem((i==0?"◌":"")+value+"     "+name) {Name="insert-"+value,AccessibleName=name};
                item.Click+=async delegate {await ArabicEdit("insert",value);};
                group.DropDownItems.Add(item);
            }
            arabicMenu.DropDownItems.Add(group);
        }
        foreach(string action in new[]{"clear","undo","redo"}) {
            string id=action;
            string label=id=="clear"?L("Remove selected diacritics…"):id=="undo"?L("Undo"):L("Redo");
            var item=new ToolStripMenuItem(label) {Name=id,AccessibleName=label};
            item.Click+=async delegate {await ArabicEdit(id,null);};
            arabicMenu.DropDownItems.Add(item);
        }
    }
    internal string ArabicCommandState {get; private set;}
    internal async Task<bool> ArabicEdit(string action,string character) {
        var tab=Current;
        ArabicCommandState="unavailable";
        if(tab==null || tab.Busy || tab.ReadOnly) return false;
        if(tab.TextView==null && (tab.Editor == null || tab.Editor.IsDisconnected)) return false;
        bool success=tab.TextView!=null ? RunTextArabic(tab,action,character) : await RunArabicEdit(tab,action,character);
        await FocusTab(tab);
        return success;
    }
    bool SelectArabicText(string address,string value,bool insert,bool slide,out int start,out int end)
    {
        start=end=0;
        using(var box=Dialog(L(slide ? "Slide text" : "Cell text")+(address.Length==0 ? "" : " · "+address))) {
            box.Name=slide ? "ArabicSlideText" : "ArabicCellText";
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(14),ColumnCount=1,RowCount=3};
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            string hint=insert ? L("Place the caret at the insertion point.") : L("Select text containing diacritics.");
            // RichEdit may inject directional formatting when its RTL handle is created.
            // The picker only selects UTF-16 offsets. Use the plain Unicode edit control.
            string display=value.Replace("\r\n","\n").Replace('\r','\n').Replace("\n","\r\n");
            var text=new TextBox {Name=slide ? "slideText" : "cellText",AccessibleName=hint,ReadOnly=true,Dock=DockStyle.Fill,
                Multiline=true,ScrollBars=ScrollBars.Vertical,HideSelection=false,Text=display};
            var actions=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill};
            var apply=HomeButton(insert ? L("Insert") : L("Preview"),false);
            apply.Name="apply";
            var cancel=HomeButton(L("Cancel"),false);
            cancel.DialogResult=DialogResult.Cancel;
            int selectedStart=0,selectedEnd=0;
            apply.Click+=delegate {
                if(text.Text!=display) {ArabicCommandState="picker text changed";box.DialogResult=DialogResult.Cancel;return;}
                int offset=text.SelectionStart,length=text.SelectionLength;
                if(insert ? length!=0 : length==0) {text.Focus();return;}
                selectedStart=ArabicSourceOffset(value,offset);
                selectedEnd=ArabicSourceOffset(value,offset+length);
                box.DialogResult=DialogResult.OK;
            };
            actions.Controls.AddRange(new Control[]{cancel,apply});
            layout.Controls.Add(new Label {AutoSize=true,Text=hint});layout.Controls.Add(text);layout.Controls.Add(actions);
            box.Controls.Add(layout);box.AcceptButton=box.CancelButton=cancel;
            box.Shown+=delegate {text.Focus();text.Select(display.Length,0);};
            if(text.Text!=display) {ArabicCommandState="picker text mismatch";return false;}
            ArabicCommandState="picker opened";
            if(box.ShowDialog(this)!=DialogResult.OK) {ArabicCommandState="picker cancelled";return false;}
            start=selectedStart;end=selectedEnd;
            return true;
        }
    }

    static int ArabicSourceOffset(string value,int displayOffset) {
        int source=0,display=0;
        while(source<value.Length && display<displayOffset) {
            char unit=value[source++];
            if(unit=='\r' || unit=='\n') {
                if(unit=='\r' && source<value.Length && value[source]=='\n') source++;
                display+=2;
            } else display++;
        }
        return source;
    }

    bool ConfirmRemoval(object count,string sample) {
        using(var preview=Dialog(L("Remove diacritics"))) {
            preview.Name="ArabicPreview";
            var layout=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(14),ColumnCount=1,RowCount=3};
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var label=new Label {AutoSize=true,Text=String.Format(L("Remove {0} diacritics from the selection?"),count)};
            var box=new TextBox {ReadOnly=true,Multiline=true,Dock=DockStyle.Fill,Text=sample,AccessibleName=L("Selection after removal")};
            var actions=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill};
            var apply=HomeButton(L("Remove"),false); apply.Name="confirm";apply.DialogResult=DialogResult.OK;
            var cancel=HomeButton(L("Cancel"),false);cancel.Name="cancel";cancel.DialogResult=DialogResult.Cancel;
            actions.Controls.AddRange(new Control[]{cancel,apply});
            layout.Controls.Add(label);layout.Controls.Add(box);layout.Controls.Add(actions);preview.Controls.Add(layout);
            preview.AcceptButton=preview.CancelButton=cancel;
            return preview.ShowDialog(this)==DialogResult.OK;
        }
    }

    bool RunTextArabic(DocumentTab tab,string action,string character) {
        var view=tab.TextView;
        string feedback=null,state;
        try {
            if(action=="insert") state=view.InsertArabic(character) ? "ok" : "context";
            else if(action=="undo") state=view.UndoEdit() ? "ok" : "empty";
            else if(action=="redo") state=view.RedoEdit() ? "ok" : "empty";
            else {
                int count;string sample;
                state=view.PrepareClear(out count,out sample);
                if(state=="ok") state=ConfirmRemoval(count,sample) ? view.ApplyClear() : "cancelled";
            }
            ArabicCommandState=action+": "+state;
            switch(state) {
                case "ok": return true;
                case "cancelled": return false;
                case "empty": feedback=action=="clear"?L("Select text containing diacritics."):L("No edit available.");break;
                case "limit": feedback=L("Select a shorter passage.");break;
                case "changed": feedback=L("Selection changed. Select the passage again.");break;
                default: feedback=L("Place the caret in editable text.");break;
            }
            return false;
        } finally { if(feedback!=null) message.Text=feedback; }
    }

    async Task<bool> RunArabicEdit(DocumentTab tab,string action,string character) {
        tab.Busy=true; RefreshUI();
        string feedback=null;
        try {
            bool scoped=action=="insert" || action=="clear";
            string scope=scoped && CalcDocument(tab) ? "cell_" : scoped && PresentationDocument(tab) ? "slide_" : "";
            var result=await tab.Editor.Call(new {cmd="arabic",tab=tab.Id,
                action=scope.Length!=0 ? scope+"prepare" : action=="clear" ? "preview" : action,character});
            ArabicCommandState=scope+"prepare: "+(string)result["state"];
            if(scope.Length!=0 && ((string)result["state"]=="cell" || (string)result["state"]=="text")) {
                int start,end;
                if(!SelectArabicText((string)result["address"],(string)result["text"],action=="insert",scope=="slide_",out start,out end)) return false;
                result=await tab.Editor.Call(new {cmd="arabic",tab=tab.Id,action=scope+(action=="clear" ? "preview" : "insert"),
                    character,start,end});
            }
            if(action=="clear" && (string)result["state"]=="ok") {
                using(var preview=Dialog(L("Remove diacritics"))) {
                    preview.Name="ArabicPreview";
                    var layout=new TableLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(14),ColumnCount=1,RowCount=3};
                    layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
                    layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    var label=new Label {AutoSize=true,Text=String.Format(L("Remove {0} diacritics from the selection?"),result["count"])};
                    var sample=new TextBox {ReadOnly=true,Multiline=true,Dock=DockStyle.Fill,Text=(string)result["sample"],
                        AccessibleName=L("Selection after removal")};
                    var actions=new FlowLayoutPanel {AutoSize=true,Dock=DockStyle.Fill};
                    var apply=HomeButton(L("Remove"),false); apply.Name="confirm";apply.DialogResult=DialogResult.OK;
                    var cancel=HomeButton(L("Cancel"),false);cancel.Name="cancel";cancel.DialogResult=DialogResult.Cancel;
                    actions.Controls.AddRange(new Control[]{cancel,apply});
                    layout.Controls.Add(label);layout.Controls.Add(sample);layout.Controls.Add(actions);preview.Controls.Add(layout);
                    preview.AcceptButton=preview.CancelButton=cancel;
                    if(preview.ShowDialog(this)!=DialogResult.OK) return false;
                }
                result=await tab.Editor.Call(new {cmd="arabic",tab=tab.Id,action=scope+"clear"});
            }
            ArabicCommandState=action+": "+(string)result["state"];
            switch((string)result["state"]) {
                case "ok": return true;
                case "empty": feedback=action=="clear"?L("Select text containing diacritics."):L("No edit available.");break;
                case "limit": feedback=L("Select a shorter passage.");break;
                case "changed": feedback=L("Selection changed. Select the passage again.");break;
                default: feedback=L("Place the caret in editable text.");break;
            }
            return false;
        } catch(Exception ex) {ArabicCommandState=ex.GetType().Name;Error(ex);feedback=message.Text;return false;}
        finally {tab.Busy=false;RefreshUI();if(feedback!=null) message.Text=feedback;}
    }
}
