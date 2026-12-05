# Windows close comparison · Notes insertion isolated

Both scenarios used the same `23b054d` Setup and Portable bytes with diagnostic harness `2e08617894e3ee0248f9610cafe347220560fcfd`. Both saved and closed the same document versions. Only the indicated step changed in each scenario. [Windows job](https://github.com/iegy/modocs/actions/runs/47433221616/job/145391757216) · [Original archive](https://github.com/iegy/modocs/actions/runs/47433221616/artifacts/15893901060) · [Archived hashes](SHA256SUMS)

| Windows scenario | Installed | Portable |
|---|---|---|
| Slideshow and Escape, notes insertion skipped | [Pass](installed-without-notes.log) | [Pass](portable-without-notes.log) |
| Notes inserted, earlier slideshow skipped | [Native Office exit](installed-without-show.log) | [Native Office exit](portable-without-show.log) |

The presentation close prompt appeared at 1,105 ms Installed and 2,339 ms Portable after the clean ODP save. Each runner recorded the same soffice.bin/KERNELBASE.dll signature. The evidence isolates the action that adds the note and preserves the slideshow path. [Installed native event](installed-native-error.log) · [Portable native event](portable-native-error.log)

The next product revision adds notes through native shape insertion and removal in a single undo transaction, avoiding the custom bridge-owned undo action for notes. Release-matched Impress verified the preserved shape geometry and style, native undo/redo, two-language text on two lines and reopen in both formats. Full Windows acceptance still executes both features. [Pinned engine controls](../impress-native/)
