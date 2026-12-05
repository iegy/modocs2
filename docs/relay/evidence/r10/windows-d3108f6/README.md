# First R10 format run · Windows Server x64

Source and binary producer `d3108f6aa354fa653b306fea7198de0456b320a7`. [Run](https://github.com/iegy/modocs/actions/runs/47425176917) · [Desktop job and failure log](https://github.com/iegy/modocs/actions/runs/47425176917/job/145366720291) · [Packaged desktop evidence](https://github.com/iegy/modocs/actions/runs/47425176917/artifacts/15893040104) · [Package](https://github.com/iegy/modocs/actions/runs/47425176917/artifacts/15892015443) · [Performance](https://github.com/iegy/modocs/actions/runs/47425176917/artifacts/15892145845)

Installed and Portable each reached `PASS 100 mixed open/close cycles` and passed shutdown during XLSX print. Both completed protected opening and editing of ODP and editable copies from OTP and POTX, save and reopen, original-byte comparison and live PDF rendering. The retained XML outputs and independent Poppler `pdftotext` output contain `Original slide` in all six samples. The [manifest](SHA256SUMS) covers the archived output and timing files.

The complete desktop job failed at its aggregate 15-minute window. The runner started the desktop process at 21:11:29 UTC and reported `Client desktop test did not exit` at 21:26:34 UTC during legacy/template checks in the final Installed Writer suite. The previously completed steps are preserved. This run did not reach final package verification, and it predates the remaining R10 features.

| Provisional file | SHA-256 |
|---|---|
| Setup EXE | `54b9d6a54cbf7c2e367e107126dfec52b71d3a0e57bf4ebc7abf10dcd5956f12` |
| Portable ZIP | `c7416c1c3b3447c0aa1c42ac7a9ea4f535b194b6d16aee14f58c6aa7734a251d` |
| Desktop evidence ZIP | `d4661c3149c0fb2a48d2ef52dabe7c63a5413c3ec6b7100e50dd875c851e333f` |

[Installed log](installed/mixed.log) · [Installed timings](installed/mixed-timings.csv) · [Portable log](portable/mixed.log) · [Portable timings](portable/mixed-timings.csv)
