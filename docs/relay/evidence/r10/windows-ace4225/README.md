# Native Office exit during ODP close

Focused diagnostics used the exact Setup and Portable bytes from `23b054d` with harness `ace42253276fdad31b98f5b30cacc23f948f6cc5`. [Job](https://github.com/iegy/modocs/actions/runs/47432508982/job/145389279230) · [Original artifact](https://github.com/iegy/modocs/actions/runs/47432508982/artifacts/15892659597) · [Archived hashes](SHA256SUMS)

After the clean ODP save, the shell reported `com.sun.star.lang.DisposedException@editor.py/890` while enumerating desktop frames after the native close dispatch. Its CloseEditor prompt appeared at 772 ms Installed and 1,794 ms Portable. The screenshot shows the editor stopped. Windows logged `soffice.bin` in `KERNELBASE.dll` for Portable, which points to native Office exit during close. The aggregate timeout had been waiting on the confirmation. [Installed prompt](installed/presentation-close-9.png) · [Portable prompt](portable/presentation-close-9.png) · [Native event](portable/native-error.log)

The same operations closed an embedded frame on Linux using the native UNO frame, pinned Impress and external X11 parent. The Windows comparison varies notes insertion and the prior fullscreen slideshow independently on the same package. The acceptance scenario still performs both. [Linux embedded trace](linux-embedded-close.log)
