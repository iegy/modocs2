# Native picture insertion and Writer input discrepancy

Windows Server x64 source and binary producer `4402c1ec1e5812edda170ea18408a5e7c05ee8c1`. [Run](https://github.com/iegy/modocs/actions/runs/47426109484) · [Desktop job](https://github.com/iegy/modocs/actions/runs/47426109484/job/145370180053) · [Windows artifact](https://github.com/iegy/modocs/actions/runs/47426109484/artifacts/15891773448) · [Archived file hashes](SHA256SUMS)

The native file picker opened and the exact PNG survived embedded save/reopen in each format and distribution. Both suites completed 100 mixed cycles. [Installed PPTX picker](installed-picture-picker.png) · [Portable ODP picker](portable-picture-picker.png) · [Installed PPTX](installed-structure.pptx) · [Portable ODP](portable-structure.odp)

The Portable Writer RTF assertion failed. The first RTF and edited RTF both encode `مند عربي` in the text body where the input was `مُستند عربي`. The retained English marker and Arabic second edit match. Inspecting the RTF Unicode control words proves the missing damma (U+064F) and seen (U+0633) were already missing in the first saved file, before reopen or RichEdit. The matching RTF scenario at `d3108f6` saved the exact expected text in both distributions. Windows has not yet isolated the cause of the initial input discrepancy. The full regression still requires exact text. [Screenshot](writer-rtf-failure.png) · [Initial RTF](writer-ar.rtf) · [Edited RTF](writer-edited.rtf) · [Assertion log](writer-rtf-error.log)

This complete run also reached the old 15-minute desktop deadline. Its overall result is failed.
