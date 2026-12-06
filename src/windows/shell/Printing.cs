using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Printing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class Shell
{
    // A GUI-subsystem child can start without a usable console input stream.
    // Watch the launching process object even while a printer driver blocks its STA.
    internal static int RunPrinter(string path, bool preview, int parentId, long parentStarted) {
        try {
            var owner = Process.GetProcessById(parentId);
            if (owner.Handle == IntPtr.Zero || owner.StartTime.ToUniversalTime().ToFileTimeUtc() != parentStarted) { owner.Dispose(); return 4; }
            var watcher = new Thread(delegate() {
                using (owner) {
                    try { owner.WaitForExit(); } finally { Environment.Exit(4); }
                }
            }) { IsBackground = true };
            watcher.Start();
        } catch (ArgumentException) { return 4; }
        catch (InvalidOperationException) { return 4; }
        catch (System.ComponentModel.Win32Exception) { return 4; }
        try {
            using (var document = new PdfPrintDocument(path, "MoDocs")) {
                if (preview) ShowPrintPreview(document);
                else return PrintSnapshot(document, null, -1);
            }
            return 0;
        } catch (Exception) { return 1; }
    }

    // Offer All, Pages and, from the preview, Current page. The native dialog
    // accepts one contiguous range; it rejects disjoint input itself.
    internal static PrintDialog CreatePrintDialog(PdfPrintDocument document,int currentPage) {
        var settings=document.PrinterSettings;
        settings.MinimumPage=1;
        settings.MaximumPage=document.PageCount;
        settings.FromPage=1;
        settings.ToPage=document.PageCount;
        settings.PrintRange=PrintRange.AllPages;
        document.CurrentPage=currentPage;
        return new PrintDialog {Document=document,UseEXDialog=true,AllowSomePages=true,AllowSelection=false,
            AllowCurrentPage=currentPage>=0 && currentPage<document.PageCount};
    }

    static int PrintSnapshot(PdfPrintDocument document,IWin32Window owner,int currentPage) {
        if(!document.PrinterSettings.IsValid) return 3;
        bool rtl=WorkspaceSettings.Read("Language","en")=="ar";
        using(var dialog=CreatePrintDialog(document,currentPage)) {
            while(true) {
                if(dialog.ShowDialog(owner)!=DialogResult.OK) return 2;
                int first,last;
                if(PdfPrintDocument.TryResolveRange(document.PrinterSettings,document.PageCount,currentPage,out first,out last)) break;
                MessageBox.Show(owner,String.Format(WorkspaceText.Get("Enter pages between 1 and {0}, for example 3-7.",rtl),document.PageCount),
                    WorkspaceText.Get("Print…",rtl),MessageBoxButtons.OK,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button1,
                    rtl ? MessageBoxOptions.RtlReading|MessageBoxOptions.RightAlign : (MessageBoxOptions)0);
            }
            document.Print();
            return 0;
        }
    }

    static void ShowPrintPreview(PdfPrintDocument document) {
        bool rtl=WorkspaceSettings.Read("Language","en")=="ar";
        bool dim=WorkspaceTheme.IsDark(WorkspaceTheme.NormalizeMode(WorkspaceSettings.Read("Theme","auto")));
        var palette=WorkspaceTheme.Find(WorkspaceSettings.Read("ThemePalette","ocean"));
        bool highContrast=SystemInformation.HighContrast;
        Color canvas=highContrast ? SystemColors.Window : palette.Canvas(dim);
        Color card=highContrast ? SystemColors.Window : palette.Card(dim);
        Color ink=highContrast ? SystemColors.WindowText : palette.Ink(dim);
        Func<string,string> label=key=>WorkspaceText.Get(key,rtl);
        var direction=rtl ? RightToLeft.Yes : RightToLeft.No;
        using(var window=new Form {Name="MoDocsPrintPreview",Text=label("Print preview"),StartPosition=FormStartPosition.CenterScreen,
            Width=900,Height=700,RightToLeft=direction,RightToLeftLayout=rtl,BackColor=canvas,ForeColor=ink,KeyPreview=true,
            AutoScaleMode=AutoScaleMode.Dpi,AutoScaleDimensions=new SizeF(96,96)}) {
            var picture=new PictureBox {AccessibleName=label("Print preview"),BackColor=Color.White};
            var preview=new DocumentCanvas(picture) {BackColor=canvas,RightToLeft=RightToLeft.No};
            preview.SetView(DocumentCanvas.Fit.Page,1);
            var renderer=new WorkspaceStripRenderer();
            renderer.SetColors(card,ink,highContrast ? SystemColors.Highlight : palette.Selection(dim),
                highContrast ? SystemColors.HighlightText : ink);
            var bar=new ViewerToolbar {AccessibleName=label("Print preview"),
                BackColor=card,ForeColor=ink,RightToLeft=direction,Renderer=renderer};
            var previous=WorkspaceText.AddCommand(bar,"Previous page");
            var next=WorkspaceText.AddCommand(bar,"Next page");
            var page=new ToolStripLabel();
            bar.Items.Add(page);
            var zoomOut=WorkspaceText.AddCommand(bar,"Zoom out");
            var zoomIn=WorkspaceText.AddCommand(bar,"Zoom in");
            var fit=WorkspaceText.AddCommand(bar,"Fit to window");
            zoomOut.Click+=delegate {preview.SetView(DocumentCanvas.Fit.Zoom,Math.Max(.2f,preview.Percent/100f-.25f));};
            zoomIn.Click+=delegate {preview.SetView(DocumentCanvas.Fit.Zoom,Math.Min(2,preview.Percent/100f+.25f));};
            fit.Click+=delegate {preview.SetView(DocumentCanvas.Fit.Page,1);};
            var print=WorkspaceText.AddCommand(bar,"Print…");
            var close=WorkspaceText.AddCommand(bar,"Close");
            WorkspaceText.SetLanguage(bar,rtl);
            var feedback=new ToolStripStatusLabel();
            feedback.Spring=true;
            feedback.TextAlign=rtl ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft;
            var status=new WorkspaceFooter(delegate {
                try { WorkspaceFooter.OpenInBrowser(WorkspaceFooter.Publisher); }
                catch(System.ComponentModel.Win32Exception) { feedback.Text=label("Could not open the default browser."); }
            });
            status.Apply(direction,renderer,card,ink,highContrast ? SystemColors.HotTrack : palette.AccentText(card));
            status.Items.Insert(0,feedback);
            int current=0;
            bool rendering=false, closeAfterRender=false;
            Action update=delegate {
                previous.Enabled=!rendering && current>0;
                next.Enabled=!rendering && current+1<document.PageCount;
                print.Enabled=!rendering;
                zoomIn.Enabled=zoomOut.Enabled=fit.Enabled=!rendering && picture.Image!=null;
                page.Text=page.AccessibleName=String.Format(label("Page {0} of {1}"),current+1,document.PageCount);
            };
            Func<int,Task> show=async target=> {
                if(rendering || target<0 || target>=document.PageCount) return;
                rendering=true;
                feedback.Text=label("Working…");
                update();
                try {
                    var rendered=await Task.Run(()=>document.RenderPreview(target));
                    var previousPage=picture.Image;
                    picture.Image=rendered;
                    if(previousPage!=null) previousPage.Dispose();
                    current=target;
                    preview.Arrange();
                    feedback.Text="";
                } catch(Exception) {
                    feedback.Text=label("Could not render the preview page.");
                } finally {
                    rendering=false;
                    update();
                    if(closeAfterRender) window.Close();
                }
            };
            previous.Click+=async delegate {await show(current-1);};
            next.Click+=async delegate {await show(current+1);};
            print.Click+=delegate {
                feedback.Text="";
                try {
                    if(PrintSnapshot(document,window,current)==3) feedback.Text=label("No printer is available. Check Windows printer settings.");
                } catch(Exception) {feedback.Text=label("Could not print this document.");}
            };
            close.Click+=delegate {window.Close();};
            window.KeyDown+=async delegate(object sender,KeyEventArgs e) {
                if(e.KeyCode==Keys.Escape) {window.Close();e.Handled=true;}
                else if(e.KeyCode==Keys.PageUp || e.KeyCode==Keys.PageDown) {
                    e.Handled=true;
                    await show(current+(e.KeyCode==Keys.PageUp ? -1 : 1));
                }
            };
            window.FormClosing+=delegate(object sender,FormClosingEventArgs e) {
                if(rendering) {e.Cancel=true;closeAfterRender=true;}
            };
            window.Controls.Add(preview);
            window.Controls.Add(status);
            window.Controls.Add(bar);
            window.Load+=delegate {
                var area=Screen.FromControl(window).WorkingArea;
                window.Size=new Size(Math.Min(window.Width,area.Width),Math.Min(window.Height,area.Height));
            };
            window.Shown+=async delegate {await show(0);};
            update();
            window.ShowDialog();
            if(picture.Image!=null) picture.Image.Dispose();
        }
    }

    internal TimeSpan PrintDeadline = TimeSpan.FromMinutes(3);
    internal static ProcessStartInfo PrinterStartInfo(string path, bool preview) {
        using (var owner = Process.GetCurrentProcess()) {
            string arguments = String.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} \"{1}\" {2} {3}",
                preview ? "--preview-snapshot" : "--print-snapshot", path, owner.Id, owner.StartTime.ToUniversalTime().ToFileTimeUtc());
            return new ProcessStartInfo(typeof(Shell).Assembly.Location, arguments) { UseShellExecute = false };
        }
    }
    internal Func<string,bool,ProcessStartInfo> PrintLauncher = PrinterStartInfo;
    async Task RunPrintProcess(DocumentTab tab, string path, bool preview, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        using (var child = new Process { StartInfo = PrintLauncher(path,preview), EnableRaisingEvents = true })
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token)) {
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            child.Exited += delegate { exited.TrySetResult(true); };
            child.Start();
            tab.PrintProcess = child;
            deadline.CancelAfter(PrintDeadline);
            using (deadline.Token.Register(delegate { exited.TrySetResult(false); })) {
                if (!await exited.Task) {
                    try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { }
                    await Task.Run(() => child.WaitForExit(3000));
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("PrintTimeout");
                }
            }
            if (child.ExitCode == 2) throw new OperationCanceledException();
            if (child.ExitCode == 3) throw new IOException("PrinterUnavailable");
            if (child.ExitCode == 4) throw new IOException("PrintParentLost");
            if (child.ExitCode != 0) throw new IOException("PrinterFailed");
        }
    }

    internal async Task PrintTab(DocumentTab tab, bool preview) {
        if (tab == null) return;
        if (tab.PrintCancel != null) { tab.PrintCancel.Cancel(); return; }
        await tab.Checkpoint;
        if (tab.Busy || tab.ImageView != null || tab.TextView != null) return;
        string operation = preview ? "print-preview" : "print";
        var clock = Stopwatch.StartNew();
        string outcome = "failure";
        journal.Write(operation + " start");
        string folder = null;
        using (var cancel = new CancellationTokenSource()) {
            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.PrintFinished = finished.Task;
            tab.PrintCancel = cancel;
            tab.Busy = true;
            tab.Surface.Enabled = false;
            RefreshUI();
            try {
                folder = EditorBridge.PrivateFolder("modocs-print-");
                string path = Path.Combine(folder, "print.pdf");
                try {
                    if (tab.PdfView != null) await Task.Run(() => File.Copy(tab.PdfView.Snapshot, path));
                    else await tab.Editor.Call(new { cmd = "export_pdf", tab = tab.Id, path });
                } finally {
                    tab.Busy = false;
                    tab.Surface.Enabled = true;
                    RefreshUI();
                }
                journal.Write(operation + " snapshot-ready duration-ms=" + clock.ElapsedMilliseconds);
                await RunPrintProcess(tab, path, preview, cancel.Token);
                outcome = "completed";
            } catch (OperationCanceledException) { outcome = "cancelled"; }
            catch (Exception ex) { Error(ex); }
            finally {
                tab.PrintProcess = null;
                tab.PrintCancel = null;
                if (tab.Busy && folder == null) { tab.Busy = false; tab.Surface.Enabled = true; }
                try { if (folder != null) Directory.Delete(folder, true); }
                catch (IOException ex) { RecordError(ex); }
                catch (UnauthorizedAccessException ex) { RecordError(ex); }
                journal.Write(operation + " " + outcome + " duration-ms=" + clock.ElapsedMilliseconds);
                finished.TrySetResult(true);
                if (!IsDisposed) { RefreshUI(); ShowLastError(); }
            }
        }
    }
}
