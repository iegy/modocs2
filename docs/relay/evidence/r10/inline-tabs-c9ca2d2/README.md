# R10 inline tab close and Arabic editors

Both distributions of product `c9ca2d2864bd30ba465620c8f76ec22612787853` passed on an isolated Windows Server 2025 desktop. The test verified package digests, opened fresh Arabic Writer, Calc and Impress sessions, and checked embedded UI locale and native Arabic tooltip metadata. It exercised both rails in Arabic and English, pointer reorder, a clean inactive close, a dirty active close with cancellation, and original file protection. The same test verified Arabic captions and accessibility metadata for the workspace controls. [Test job](https://github.com/iegy/modocs/actions/runs/47485733703/job/145568565861) · [Complete captures and logs](https://github.com/iegy/modocs/actions/runs/47485733703/artifacts/15917834065) · [Exact Setup and Portable bundle](https://github.com/iegy/modocs/actions/runs/47485733703/artifacts/15918571734) · [Verified package hashes](verified-SHA256SUMS)

The layout captures show the Arabic shell after changing the shell language with existing editors open. The fresh editor captures show the native Arabic interface created at startup.

| Scenario | Capture |
| --- | --- |
| Setup horizontal tab rail | [Arabic shell and inline close](installed-ar-horizontal-before-drag.png) |
| Portable vertical tab rail | [Arabic shell and inline close](portable-ar-vertical-before-drag.png) |
| Writer | [Fresh Arabic DOCX editor](installed-native-ar-docx.png) |
| Calc | [Fresh Arabic XLSX editor](portable-native-ar-xlsx.png) |
| Impress | [Fresh Arabic PPTX editor](portable-native-ar-pptx.png) |
