# Release-matched native Impress controls

The controls ran on Linux LibreOffice 26.8.3.1, build `861effc5289d539f15c4c18d1ba8579ffd78728b`. The official Linux archive matched SHA-256 `e7cd3538e85818ff9dd9bb65386769fde927011242aace5a144989f4000dcabf`. An isolated native UNO profile exercised the same dispatch and protected publication paths used by the Windows controller. These are engine controls. The packaged Windows GUI runs have their own evidence.

- In PPTX and ODP, native insert added a blank after the marked slide, move earlier changed the order, move later restored it and delete removed the correct slide. Duplicate preserved the source slide text. Native undo and redo changed the count from one to two and back as expected.
- Both formats accepted the title-only layout. A normalized local PNG became an embedded GraphicObjectShape. Native undo removed it and redo restored it. Independent archive readers found both embedded images in the [PPTX control](photo.pptx) and [ODP control](photo.odp).
- The bounded PPT control duplicated the bilingual test slide, saved and validated a protected PPT copy, reopened it in native Impress and exported a [rich PPTX](legacy-reopened.pptx). Both slides retained Mo Slides legacy and عرض قديم. The original PPT bytes were compared. Legacy picture streams and custom program/timeline payloads remained refused.
- Mo Arabic removed only the selected damma from the plain text shape. Undo restored the mark and its distinct color, redo removed it, and caret insertion added fatha. The [saved ODP](arabic-slide.odp) contains A🟦 مَهندس ۖ سَ and the original green text run. Poppler extracted the Arabic word from the [slide PDF](arabic-slide.pdf).
- The [notes control](notes-native.odp) stored Presenter cue · ملاحظات العرض, supported undo and redo, and kept the cue outside the default slide PDF.
- On an isolated Linux X server, the native presentation command started the fullscreen Impress slideshow. A keyboard Escape event sent to the slideshow ended it, and UNO confirmed the running state changed. [Slideshow input replay](slideshow-keyboard.log)
- The shared controller's recovery request wrote PPTX, ODP and rich PPTX from legacy PPT. Independent markup inspection found both edited slides. Generation checks skipped the redundant checkpoint, and dirty state and source bytes were preserved. [Recovery request replay](recovery-controller.log)
- The native presenter-note undo transaction preserved the empty placeholder's geometry and style. Undo restored that placeholder and redo restored both bilingual lines. Existing notes were retained on a second Add request. The edited notes survived reopening [PPTX](native-reversible-notes.pptx) and [ODP](native-reversible-notes.odp). [Controller test log](notes-product.log)
- The native `InsertTable` dispatch created an editable 2 × 2 table. The UNO model set the text box, rectangle, ellipse, master and 800 ms crossfade for the control. The engine reopened both [PPTX](content.pptx) and [ODP](content.odp) with the bilingual cells, applied master and fade intact. Independent XML readers verified the editable cells, geometry, master references and fade. Poppler extracted the bilingual cells and text box and the applied master footer from the [PPTX PDF](content-pptx.pdf) and [ODP PDF](content-odp.pdf). [Native replay log](content-engine.log)

The [Arabic selection and close replay](verify-arabic-selection.py) uses the immutable packaged-test ODP fixture. Run it from the repository root with the release-matched UNO Python and an isolated Impress process listening on the named pipe.

```sh
PYTHONPATH="$PWD/src/windows/shell" "$office_program/python" docs/relay/evidence/r10/impress-native/verify-arabic-selection.py "$pipe_name"
```

The [SHA-256 manifest](SHA256SUMS) covers these exact outputs. XML/media inspection and the PDF self-comparison ran locally. Native Windows virtual printing, physical printing and native client acceptance require their own results.

[Mohammed Hussein | iegy.net](https://iegy.net)
