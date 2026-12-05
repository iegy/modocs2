# Mo Arabic slide selection failure · Windows Server x64

Both packaged desktops at `fee51c782755664e5324adf9ec16ede2245159a4` failed before the Mo Arabic text picker opened. [Windows run](https://github.com/iegy/modocs/actions/runs/47427651395) · [Desktop job](https://github.com/iegy/modocs/actions/runs/47427651395/job/145376018609) · [Original evidence](https://github.com/iegy/modocs/actions/runs/47427651395/artifacts/15890743253) · [Hashes](SHA256SUMS)

The screenshots show a three-object selection after Ctrl+A. `arabic-input.odp` contains the bilingual text box and the title and content placeholders. The product correctly refuses to edit multiple objects at once. [Installed screenshot](installed/mixed-failure.png) · [Portable screenshot](portable/mixed-failure.png)

The same version of Impress on an isolated Linux X server reproduced the refusal with native Ctrl+A. Native Tab after Escape selected each of the two empty placeholders, then the text box. The shell harness now sends those keys to the already-focused Impress window and checks the exact bilingual shape text through the existing controller request. The cancel, preview, confirmation, mark restoration and original-file assertions remain. [Native keyboard replay](native-keyboard.log)
