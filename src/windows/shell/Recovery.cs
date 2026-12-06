using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class Shell
{
    static readonly string recoveryRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoDocs", "Recovery");
    readonly Timer recoveryTimer = new Timer { Interval = 30000 };
    bool recovering;

    static string RecoveryExtension(DocumentTab tab) {
        if(tab.ImageView!=null) return ".png";
        switch (tab.Extension) {
            case ".xls": return ".xlsx";
            case ".ppt": return ".pptx";
            default: return tab.Extension;
        }
    }

    static string RecoveryPath(DocumentTab tab) {
        return Path.Combine(recoveryRoot, tab.RecoveryId + RecoveryExtension(tab) + ".recovery");
    }

    static void ClearRecovery(DocumentTab tab) {
        try { File.Delete(RecoveryPath(tab)); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static void StoreRecovery(string target, byte[] plain) {
        if (plain.LongLength > 100L * 1024 * 1024) throw new IOException("RecoverySize");
        Directory.CreateDirectory(recoveryRoot);
        string next = target + ".new";
        try {
            byte[] encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            using (var output = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None)) {
                output.Write(encrypted, 0, encrypted.Length);
                output.Flush(true);
            }
            if (File.Exists(target)) File.Replace(next, target, null); else File.Move(next, target);
        } finally { File.Delete(next); }
    }

    internal async Task CheckpointEdits() {
        if (recovering || closing) return;
        recovering = true;
        try {
            foreach (var tab in tabs.Pages.ToArray()) {
                if (closing || tab.IsDisposed || !tab.Dirty || tab.Busy || (tab.ImageView == null && tab.TextView == null && (tab.Editor == null || tab.Editor.IsDisconnected))) continue;
                var settled = new TaskCompletionSource<bool>();
                tab.Checkpoint = settled.Task;
                tab.Busy = true;
                try {
                    string target = RecoveryPath(tab);
                    if (tab.TextView != null) {
                        if (tab.TextView.Revision == tab.RecoveryGeneration) continue;
                        byte[] plain = tab.TextView.RecoveryBytes();
                        await Task.Run(delegate { StoreRecovery(target, plain); });
                        tab.RecoveryGeneration = tab.TextView.Revision;
                    } else if (tab.ImageView != null) {
                        if (tab.ImageView.Revision == tab.RecoveryGeneration) continue;
                        using (var bitmap = tab.ImageView.CloneImage()) await Task.Run(delegate {
                            using (var content = new MemoryStream()) {
                                bitmap.Save(content, System.Drawing.Imaging.ImageFormat.Png);
                                StoreRecovery(target, content.ToArray());
                            }
                        });
                        tab.RecoveryGeneration = tab.ImageView.Revision;
                    } else {
                        var reply = await tab.Editor.Call(new { cmd = "recovery", tab = tab.Id, generation = tab.RecoveryGeneration });
                        if (!(bool)reply["changed"]) continue;
                        string staged = Path.Combine(tab.Editor.Session, tab.Id.ToString(), "recovery" + RecoveryExtension(tab));
                        await Task.Run(delegate {
                            try { StoreRecovery(target, File.ReadAllBytes(staged)); }
                            finally { File.Delete(staged); }
                        });
                        tab.RecoveryGeneration = Convert.ToInt32(reply["generation"]);
                    }
                } catch (Exception) {
                    message.Text = L("Recovery copy unavailable. Save a copy now.");
                } finally { tab.Busy = false; settled.TrySetResult(true); }
            }
        } finally { recovering = false; }
    }

    async Task RestoreCopy() {
        if (!Directory.Exists(recoveryRoot) || Directory.GetFiles(recoveryRoot, "*.recovery").Length == 0) {
            message.Text = L("No recovery copies available."); return;
        }
        using (var source = new OpenFileDialog { InitialDirectory = recoveryRoot, Filter = L("Recovery copies")+"|*.recovery" }) {
            if (source.ShowDialog(this) != DialogResult.OK) return;
            string ext = Path.GetExtension(Path.GetFileNameWithoutExtension(source.FileName));
            if (!WriterFormat(ext) && !CalcFormat(ext) && !PresentationFormat(ext) &&
                !TextFiles.IsText(ext) && ext != ".png") return;
            using (var output = new SaveFileDialog { Title = L("Restore to a new file"), Filter = "*" + ext + "|*" + ext, DefaultExt = ext.Substring(1) }) {
                if (output.ShowDialog(this) != DialogResult.OK) return;
                string selected = source.FileName, dest = output.FileName;
                try {
                    await Task.Run(delegate {
                        if (new FileInfo(selected).Length > 101L * 1024 * 1024) throw new IOException();
                        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(selected), null, DataProtectionScope.CurrentUser);
                        string temp = Path.Combine(Path.GetDirectoryName(dest), Guid.NewGuid().ToString("N") + ".tmp");
                        try {
                            using (var file = new FileStream(temp, FileMode.CreateNew)) { file.Write(plain, 0, plain.Length); file.Flush(true); }
                            File.Move(temp, dest);
                        } finally { File.Delete(temp); }
                    });
                    await OpenDocument(dest);
                } catch (Exception) { message.Text = L("Could not restore to that file."); }
            }
        }
    }
}
