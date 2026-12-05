# Legacy PPT checkpoint · Windows Server development evidence

Windows run `47426898782` passed on `7c589165bb38249190bd1735ad4d57be82fd5e59`. It precedes the later Mo Arabic, slideshow and protected legacy recovery changes. [Run](https://github.com/iegy/modocs/actions/runs/47426898782) · [Packaged GUI](https://github.com/iegy/modocs/actions/runs/47426898782/job/145372586470) · [Independent inspections](https://github.com/iegy/modocs/actions/runs/47426898782/job/145380371074) · [Digest verification](https://github.com/iegy/modocs/actions/runs/47426898782/job/145380548433)

| Verified standalone artifact | SHA-256 |
|---|---|
| [Setup EXE](https://github.com/iegy/modocs/actions/runs/47426898782/artifacts/15890972946) | `1634bd2c89de24b543c1be70e47a5ac1ca394aef68ce0d0296793575c0a0fa28` |
| [Portable ZIP](https://github.com/iegy/modocs/actions/runs/47426898782/artifacts/15890788111) | `c4bdb5b8fecbb24b63a83398c47fc97bf5dcf9b87caac8fa74005cde4deea1ce` |

Installed and Portable each recorded all 100 mixed cycles. Native PPT edits preserved the two original English and Arabic strings at same-format reopen. The rich PPTX copies retain both slides. Independent Poppler extracted `Mo Slides legacy` and `عرض قديم` on both PDF pages in both distributions. [Packaged logs and screenshots](https://github.com/iegy/modocs/actions/runs/47426898782/artifacts/15893156597) · [Archived artifacts and SHA-256](SHA256SUMS)

| Median, Windows Server x64 | Installed | Portable |
|---|---:|---:|
| PPTX mixed open, 10 samples each | 448 ms | 448 ms |
| ODP mixed open, 10 samples each | 1,045 ms | 1,052 ms |
| PPT mixed open, 10 samples each | 198 ms | 198.5 ms |
| First Writer open, 10 launches each | 6,237 ms | 6,054 ms |
| First Writer application tree private memory | 393.58 MiB | 393.77 MiB |

With the 900 MiB application-tree cap, median first Writer open was 6,214 ms and private memory was 408.77 MiB over ten launches. The independent reference Windows 10/11 cold open below 3 s and memory below 300 MB gates remain open. [Full performance samples](https://github.com/iegy/modocs/actions/runs/47426898782/artifacts/15891798083) · [Archived constrained samples](performance/samples.csv)

[Mohammed Hussein | iegy.net](https://iegy.net)
