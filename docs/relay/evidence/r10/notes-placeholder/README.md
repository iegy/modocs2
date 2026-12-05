# Presenter notes on a duplicated slide

In a5513dc the complete Windows slide sequence stopped at the native Undo assertion in both distributions. On Linux the same sequence left a populated redo stack but zero NotesShape objects on the duplicated slide. Both formats began with one empty native placeholder per slide. [Original Windows diagnostics](https://github.com/iegy/modocs/actions/runs/47434586906/artifacts/15894589417)

The text-tool implementation in d14de1e passed both Windows distributions with synchronized harness a8c9aed. During repeated editing in pinned Linux Impress it could enable the text tool without committing the note. Independent inspection of ODP also found a direct Latin typeface on the Arabic runs after InsertSymbol. [Passing Windows desktop traces](https://github.com/iegy/modocs/actions/runs/47459073044/artifacts/15906712392)

The revised product uses native Impress Delete for the selected original notes placeholder, grouped with insertion of the formatted replacement. Native undo restores the registered original. The shape title, notes style, position, size, presentation role and both slides' text were checked in memory. The synthetic note used a title, green text, a complex-script Amiri typeface and two lines of bilingual text with combining marks.

Pinned Impress 26.8.3.1 opened the two fixture formats alternately four times each. Every round exercised slide creation, reordering, deletion, duplicate, native undo/redo, Notes and Normal views, then note insertion, undo to an empty placeholder, redo, save, CloseFrame, reopen and CloseFrame again. Each round verified the exact reopened Arabic run used Amiri. The PPTX filter rounded the saved populated placeholder dimensions by one hundredth of a millimetre in each direction. Windows slideshow, focus, packaging and memory results are tracked in Actions.

[Eight native round trips](native-replay.log) · [Saved PPTX](fixed.pptx) · [Saved ODP](fixed.odp) · [SHA-256](SHA256SUMS)
