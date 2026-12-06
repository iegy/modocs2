# Windows document capabilities

This matrix distinguishes the shell from engine-only round trips. “Pending” requires fixture-based evidence. The native workstation gate is R23.

R09 passed Windows Server development acceptance with the f39460b packages and a027b3d harness. Both distributions passed 100 mixed cycles, the XLSX pivot refresh, Save As, Save a Copy, in-place Save, exact previous-version retention and independent spreadsheet output and virtual-print inspection across seven formats. A physical keyboard replay of the intermittent name-box overstep remains in the native client gate. [Accepted packages and evidence](evidence/r09/desktop-a027b3d/) · [Name-box input replay](evidence/r09/name-box-8739728/)

| Formats | Open in shell | Create / edit / save copy | PDF conversion | Print / preview |
|---|---|---|---|---|
| DOCX | Server GUI verified | Blank Writer, bilingual edit and create-only save/reopen verified on Server. Independently inspected native headless DOCX layout, comments, tracked changes, table, image and TOC | Verified | Pending |
| XLSX | Installed and Portable, Windows Server x64 | Advanced edit/save/reopen retained B2=10, SUM=16, conditional rule, chart ranges, filter, frozen B2 and protected sheet. New chart and pivot retain total 13. A refreshed pivot retains the Arabic caption and total 21 through all three Save modes | Verified bilingual content | Virtual print verified |
| PPTX | Server GUI verified | R02 fixture editing and save. R10 slide insert, duplicate, reorder, delete, undo/redo, title-only layout and local raster embedding verified on release-matched Linux. Bilingual notes and native slideshow are exercised in the pending packaged suite | Verified | Presentation-specific print fidelity pending |
| UTF-8 TXT | Server GUI verified | Edit/save-copy verified | Pending | Pending |
| PDF | Dedicated PDFium viewer, bilingual fixture raster and direct logical text copy verified on Server. Password-protected PDFs ask for the password; owner-restricted PDFs open view-only (R12) | Organize, rotate, delete, insert, extract, split, highlight, notes, undo/redo and protected save (R11). Protection, cleaning, watermark, numbers, true redaction, Privacy Shield, forms and signatures (R12). See the PDF section below | Not applicable | Bilingual virtual output independently checked on Server. Physical printer acceptance pending |
| PNG | WIC viewer verified on Server | Rotate, flip, undo/redo, PNG and white-background JPEG copy verified | — | Pending |
| JPG, JPEG | WIC viewer verified in 100-cycle packaged tests | JPEG encoding independently decoded after editing a PNG. JPEG-source edit fidelity remains open | — | Pending |
| ODT | Installed and portable Arabic Writer reopen verified on Windows Server at 70c03c8 | Bilingual creation, protected save and recovery verified. f500ee0 passed Arabic RTL layout, table, comments, find/replace, spelling and revision review in both packages. Windows image insertion and exact embedded PNG pixels independently verified in both packages at e832f5c | Live PDF and independent content markers verified in both distributions | Virtual print independently matched on both at f500ee0. The bounded PDFium preview rendered and navigated two pages on both at 4c9727a, with independent screen and print inspections. Physical printer gate remains in R23 |
| RTF (safe text and formatting subset) | Installed and portable Arabic Writer reopen verified on Windows Server at d957083 | Protected create, edit/save and bilingual text independently verified with RichEdit in both packages. Fields, objects and raw binary controls remain excluded | Pinned Linux Writer exported an independently checked one-page PDF. Packaged live export evidence pending | Pending |
| DOC (Word 97–2003 subset) | Installed and portable Writer reopen verified on Windows Server at 5197d66 | Protected create/edit/save and bilingual native round trip verified in both packages at 5197d66. Fields, linked objects, attached templates and unverified binary data remain excluded | Live export implemented. DOC-specific output evidence pending | Pending |
| DOTX, OTT | Native template load verified in installed and portable Windows Server at d957083 | New DOCX or ODT copies preserve the bilingual content and original template bytes | Uses the generated document path | Pending |
| XLTX | Protected template, both packages | Budget creation and XLSX reopen retained ميزانية, wrapped A1, frozen B2, SUM=13 and two-decimal formatting | Verified | Virtual print verified |
| ODS, OTS | Protected native workbook and template, both packages | OTS-derived ODS retained the edited amount and recalculated total 16 after reopen. Both packages retained a new chart and worksheet-backed pivot. Pinned Linux also refreshed a pivot and retained its Arabic caption | Verified | Virtual print verified |
| UTF-8 CSV, TSV | Literal UTF-8 fields, both packages | Native edit, XLSX save and per-sheet values export verified. Raw exports retained leading zeros, Arabic text, quotes, embedded newline and row widths | Verified | Virtual print verified |
| XLS (bounded BIFF8) | Protected native import, both packages | Budget edit/save/reopen, shared formulas, frozen panes, conditional formatting, local charts and active Arabic filtering passed in both packages. Legacy pivot caches remain unsupported, and the native XLS exporter omitted custom caption metadata in the tested layout | Verified for budget | Virtual print verified for budget |
| ODP, OTP | Protected native Impress open and template round trips passed in both distributions at d3108f6 | Blank ODP and editable copies from OTP use native save and protected recovery. Packaged save, reopen and original bytes checked in both distributions at d3108f6. Native slide operations, title layout, raster embedding and undo/redo verified on release-matched Linux | Live Windows outputs independently inspected at d3108f6 | Existing PDF-snapshot print/preview path. Format-specific acceptance pending |
| POTX | Protected native Impress open passed in both distributions at d3108f6 | Creates an editable PPTX copy. Windows save/reopen and original template bytes checked in both distributions at d3108f6 | Packaged output independently inspected through the created presentation | Through the created presentation |
| PPT (bounded PowerPoint 97–2003) | Native Impress after CFB and record preflight in both Windows Server distributions at 7c58916. Pictures, unverified timeline data, OLE, links, macros and incremental histories are refused | Blank creation, protected same-format save, reopen and bilingual rich PPTX copy passed in both distributions at 7c58916. Protected PPTX recovery pending Windows verification | Independently inspected bilingual live PDF in both Windows distributions at 7c58916 | Format-specific acceptance pending |
| LOG, Markdown, HTML, XML, JSON, EPUB, XPS | Pending R15 | Pending per format | Pending | Pending |
| TIFF, WebP, BMP, GIF, SVG, ODG, ICO, HEIC, MHTML | Pending R13/R15 evaluation, including local decoding and license checks | Pending per format | Pending | Pending |
| DOCM, XLSM, PPTM | Refused by shell; macro and embedded active content blocked during OOXML preflight | Pending preservation review; never silently strip macros | Pending | Pending |

Windows Server at a727739 verified Writer's automatic web hyperlink after typing `www.iegy.net` and Space in Arabic text. All eight DOCX/ODT cases across Setup and Portable saved and reopened, recovered the last distinctive edit into a separate file, and preserved the source bytes. Independent XML and PDF annotation checks distinguished the linked and control cases. XLSX, ODS, PPTX and ODP still reject the external links in the four recorded preflight fixtures. [Windows outputs and exact package hashes](evidence/r10/windows-writer-links/after/) · [Six-format preflight evidence](evidence/r10/windows-writer-links/format-probes/)

R18 verifies associations, offline packaging and fidelity. Default applications must remain under Windows user control. R16 integrates Mo Drop — Powered by Jisr and verifies opening supported received files through the workspace's protected open path. [R02 engine evidence](R02-WINDOWS-ENGINE.md) · [R05 packaged GUI](https://github.com/iegy/modocs/actions/runs/47066008555/job/144113154020)

R07 verified all nine Mo Arabic marks in a saved and reopened DOCX, selection-only removal in DOCX and UTF-8 TXT, and undo/redo in saved DOCX copies on Server x64. Native cell, slide and PDF text contexts still need their own evidence. [Interactive checks and independent output inspection](R07-ARABIC-CLOSE.md)

R10 Mo Arabic supports a single selected Impress text or notes shape with plain text portions. Release-matched Linux verified selection-only removal, exact surviving character color, undo/redo and insertion in PPTX and ODP. On Windows Server 2025, Setup and Portable passed scoped removal, caret insertion, native undo/redo, saved formatting and exact reopen in ODP and PPTX through the Mo Arabic toolbar at `7f7857a`. [Focused Windows results](https://github.com/iegy/modocs/actions/runs/47473057619/job/145529154652)

Windows Server `4402c1e` verified the native file picker and embedded PNG pixels in PPTX and ODP in both distributions. Legacy PPT recovery uses a protected PPTX checkpoint. Installed and Portable DPAPI round-trip verification remains pending. [Windows picture and regression evidence](evidence/r10/windows-4402c1e/)

Windows Server `f8ece63` confirmed the native PPTX slideshow and keyboard return. The next ODP tab saved cleanly after notes and picture and then lost its native editor during close. The exact-package diagnostic captured the native Office failure. [Windows outputs and original close traces](evidence/r10/windows-f8ece63/) · [Native error and dialogs](evidence/r10/windows-ace4225/)

The revised notes transaction preserves native undo, the notes style, direct formatting and script-specific typefaces. Pinned Impress reopened the exact Arabic run in Amiri in both formats. A synchronized Windows harness also verified the earlier d14de1e package in both distributions. [Native evidence](evidence/r10/notes-placeholder/) · [Earlier Windows diagnostic](https://github.com/iegy/modocs/actions/runs/47459073044/artifacts/15906712392)

Windows d14de1e verified both saved formats on Setup and PPTX on Portable. The Portable ODP diagnostic stopped before data entry. Linux stress also exposed intermittent failure entering notes and a complex-script font override. [Diagnostic outputs](https://github.com/iegy/modocs/actions/runs/47457798027/artifacts/15906326610)

On a duplicated slide, undo in a5513dc removed the notes role in both formats. In-place editing on pinned Linux now restores the empty NotesShape and reapplies two lines with Arabic combining marks. Full Windows closure remains pending. [Failure on Setup and Portable](https://github.com/iegy/modocs/actions/runs/47434586906)

The two Windows distributions passed the slideshow and close with the note action omitted. Both reproduced the close failure after Add presenter notes without the slideshow. The native notes replacement maintains the placeholder's style and dimensions and verified bilingual save, reopen and undo/redo on pinned Linux. [Exact-package Windows comparison](evidence/r10/windows-2e08617/) · [Native outputs](evidence/r10/impress-native/)

PPTX and POTX preflight rejects program and macro actions, signed packages, OLE and control objects, XML document types and external relationships. Ordinary internal slide navigation is allowed. [Release-matched native outputs](evidence/r10/impress-native/)

Release-matched Impress preserved editable bilingual tables, text boxes, rectangles, ellipses, the applied master and a crossfade in PPTX and ODP. Independent markup inspection and rendered bilingual text checks passed. [Native control files and PDF comparisons](evidence/r10/impress-native/)

R08's native LibreOffice replay verified selection-only removal, preservation of unrelated combining marks, caret insertion and undo/redo through save/reopen for DOCX, ODT, DOC and RTF on Linux. Independent Poppler extraction verified an English marker and the revised Arabic word in each one-page PDF. The installed and portable Windows workflows remain the desktop evidence for these formats. [Replays, saved documents and PDFs](evidence/r08/linux-writer/formats) · [Check logs](evidence/r08/linux-writer/results.log)

R07.1 separates live Writer/Calc/Impress/TXT PDF export from saved-file conversion. The packaged staged Writer exported unsaved bilingual text verified with Poppler at 02708cc. PDFium implements the page view; text extraction depends on Unicode mapping. R11 and R12 PDF editing is described in the PDF section below. WIC implements PNG/JPEG viewing, lossless rotation/flip of decoded pixels, undo/redo and create-only PNG/JPEG publication. JPEG encoding is lossy. R13 image adjustments and R23 native client gates remain open. See R07.1-STABILIZATION.md for artifact-specific results.

## PDF editing fidelity (R11 and R12)

Engines: PDFium (pypdfium2) for rendering, text, annotations, forms and content edits; qpdf (pikepdf) for encryption, cleaning, compression and signature preparation; fontTools for subsetting the fonts MoDocs embeds. Every save is a full qpdf rewrite, so unreferenced objects (for example removed redaction content) are not carried into the output. The opened original is never rewritten; saves publish a new file or update a copy this tab published earlier, retaining the previous version.

| Operation | What is preserved or produced | Known limitations |
| --- | --- | --- |
| Organize, extract, split, insert | Page order, rotation, content, annotations | Bookmarks and structure tags pointing at deleted pages are not rebuilt |
| Highlight, sticky note | Standard Highlight and Text annotations that other readers display | No free-text boxes or drawing annotations |
| Password protection | AES-256 (R6) with a user password and an optional owner password; a protected PDF keeps its password on saved copies | Opening needs a password that grants modification for editing; otherwise the PDF is view-only and cannot be re-saved, extracted or signed |
| Cleaning | Removes document properties, XMP metadata, attached files (including PDF 2.0 associated files) and JavaScript or automatic actions when selected | Layers and form fields are reported by Privacy Shield, not removed |
| Compression | Object streams and recompressed Flate streams | Images are not downsampled |
| Watermark, page numbers | Real text with the system font (Tahoma, Arial or Segoe UI; DejaVu Sans as fallback), subset to the used glyphs. Arabic is shaped to presentation forms in visual order | Text extracted from the watermark or numbers returns Arabic presentation forms, not the original letters |
| True redaction (selection, area, every match, Privacy Shield findings) | The page becomes a 150 dpi raster with black boxes. Text outside the boxes stays searchable as invisible text; characters of a touched line outside the boxes are re-added as invisible text. Annotations touching a box are removed | A redacted page loses vector sharpness and its original fonts. Links and form fields on that page that touch a box are removed. Invisible text uses a standard font, so copied spacing can differ slightly |
| Mo Privacy Shield | Reports document properties, XMP, attachments, JavaScript, layers, form fields, comments, and finds emails, phone numbers, Egyptian national IDs, Luhn-valid card numbers and IBANs with masked samples | Pattern matching only; names and addresses are not detected. Scanned pages need OCR (R14) first |
| Forms | Text fields, check boxes, radio buttons, combo boxes and list boxes, including Arabic values | Signature fields are listed but signed through Digital signature. XFA forms are not supported. JavaScript calculations do not run |
| Handwritten signature | An image (transparent PNG-like XObject) of the drawn signature placed on the page | Not a digital signature: it does not identify the signer or detect later changes |
| Digital signature | Detached CMS (adbe.pkcs7.detached, SHA-256) from a Windows certificate with a private key, covering the whole saved copy, published to a new file | Invisible signature (no visual appearance). No timestamp authority or long-term validation data. A password-protected signed copy is not produced |
| Signature verification | Integrity of the signed bytes, certificate chain on this PC and whether the signature covers the whole file | Offline: revocation (CRL/OCSP) is not checked. Only CMS-based subfilters are verified |
| Mo Smart Compare | Word-level text differences per page and a visual difference score from grayscale thumbnails | Pages are compared by position; moved pages appear as changes. Scanned pages compare visually only |
| Export text | UTF-8 text of every page in logical order | Layout and tables are not reconstructed |

## Mo Archive capabilities tracked in R15

Mo Archive is the seventh dedicated editor, opened from Home beside Mo Scan. Every operation runs in the batch worker through libarchive, with progress and Stop. “Engine verified” means `tests/test_archive.py` passed against libarchive 3.7.2 on Linux CI. The Windows build uses its own libarchive DLL, which the package gate and the `batch` smoke must exercise before a Windows cell reads “verified”.

| Format | Browse or inspect without full extraction | Create / extract | Selected entries and archive updates | Compression and protection |
|---|---|---|---|---|
| ZIP | Engine verified: entries listed from headers; one entry staged into a private folder and opened view-only in a tab | Engine verified round trip with UTF-8 names / engine verified | Engine verified selected extract, add, remove and rename. Updates rebuild into a private file, read every entry back and only then replace the original | Engine verified levels 0, 1, 6 and 9 (stored is larger than maximum). AES-256 creation, wrong-password refusal and protected updates engine verified |
| 7Z | Engine verified listing and staging | Engine verified round trip / engine verified | Engine verified through the same rebuild path | Levels accepted by the writer; size differences not yet measured. No encryption: libarchive cannot write encrypted 7Z, so MoDocs refuses a password for 7Z |
| TAR | Engine verified listing and staging | Engine verified round trip (pax) / engine verified | Engine verified through the same rebuild path | Standalone TAR has no compression level or encryption |
| TAR.GZ | Engine verified listing as TAR and staging | Engine verified round trip / engine verified | Engine verified through the same rebuild path | GZIP levels; no encryption |
| GZIP | Engine verified: one logical file named after the archive | Engine verified one-file creation / engine verified | Adding a second file is refused with a clear message. Rename and remove are not offered | GZIP levels; no built-in encryption |
| RAR (4 and 5) | Engine verified listing, including Unicode names and solid RAR5 | Creation outside R15 scope / engine verified extraction | Engine verified selected extraction. The window disables every change for RAR | Encrypted RAR is refused with “cannot open encrypted RAR files”: libarchive cannot decrypt RAR. Creation of encrypted archives outside R15 scope |

Safety, engine verified for every format: names that climb out of the folder, rooted, drive or device names, case-only duplicates, links and special files are listed in red and skipped on extraction; extraction writes into a private folder inside the destination and moves it into place only when complete; limits of 100,000 entries, 16 GiB expanded and a 1,000:1 ratio above 256 MiB stop bombs; free space is checked first; Stop removes the partial output and leaves the original unchanged. Mo Automation archive steps are pending.

## Mo Text capabilities tracked in R15

Mo Text opens TXT, LOG, Markdown, JSON, XML and HTML in a workspace tab. It uses the RichEdit control (msftedit) and needs no office controller. “Logic verified” means the file layer (`TextFiles.cs`) passed a Mono probe on Linux. “Windows” cells wait for the `batch` smoke (`CheckText`).

| Area | Behaviour | Evidence |
|---|---|---|
| Encodings | Detects UTF-8 with or without BOM, UTF-16 LE/BE (with or without BOM), Windows-1256 and Windows-1252. Bytes that do not decode in the detected encoding are refused, never replaced. Data with NUL characters is refused as binary. The file can be reopened in another encoding, and saved in any listed encoding. | Logic verified; Windows pending |
| Line endings | CRLF, LF and CR are detected and kept on save. Mixed endings are reported in the status bar and normalized to the chosen ending. | Logic verified; Windows pending |
| Saving | “Save” of an opened file always asks for a new name; the original is untouched. Later saves update only the copy this tab published, keeping the exact previous bytes beside it. Saves are refused if that copy changed on disk. Characters that the chosen encoding cannot hold block the save with a message, never a substitution. | Logic verified; Windows pending |
| Editing | Find, find previous, replace, replace all (one undo step), match case, go to line (Arabic-Indic digits accepted), wrap, right-to-left toggle (automatic for Arabic text), zoom, plain-text paste. | Windows pending |
| Colors | JSON, XML, HTML, Markdown and log files are colored. Recoloring after edits stays out of the undo history (Text Object Model undo suspension). Files over one million characters open without colors. | Windows pending |
| JSON and XML | Structure check, and formatting that changes whitespace only. XML refuses DTDs and external entities. | Logic verified; Windows pending |
| Recovery and limits | An encrypted UTF-8 snapshot of unsaved text every 30 seconds. Files above 32 MB are refused. | Windows pending |
| Mo Arabic | Insert marks, letters and punctuation at the caret, remove marks from the selection after a preview and confirmation, undo and redo, all inside the text tab. | Windows pending (existing selection smoke now runs against Mo Text) |
| Not offered yet | Printing and PDF export of text tabs (these went through Writer before Mo Text), HTML preview. | — |

## Mo Automation and Mo Batch operation matrix

The following approved rows await workflow evidence. In R13–R16 record exact input format, output format, verified operation and limits, adapter and version, preflight policy, a real fixture, result inspection and original hashes where applicable. Reuse the editor and tool capabilities above. A verified editor action becomes an Automation action after checking the adapter and chain end to end. [Owner approval](https://github.com/iegy/modocs/pull/18#issuecomment-7411401069)

| Operation | First owning phase | Evidence to record |
|---|---|---|
| Rename and organize local images, documents and general files. Detect content duplicates | R13 | File scope and unchanged content, extension policy, metadata sort coverage, collisions, byte verification and recoverable journal |
| Office/PDF and image conversion, compression, resize, watermark, explicit metadata cleaning, supported page/image/text extraction | R13 and the relevant editor/tool phase | Each input-output pair, formatting/quality limits and independent validation, explicit selection of any privacy removal |
| Enhanced images or scans to OCR text or searchable PDF | R14 | Supported Arabic/English images, extraction accuracy, page order and verified searchable output |
| ZIP/TAR/7Z/GZIP creation and verified read operations, RAR browse/extract, read-only Mo Rescue | R15 | The per-archive limitations above, integrity tests, supported damaged inputs and recoverable results |
| Authorized encrypted backup through Mo Vault | R16 | Source and restored hashes, approved file scope, authenticated encryption and recovery evidence |

R22 validates eligible chains with actual outputs from each adapter. R19 imports this verified matrix and supported limitations into both searchable manual editions. [Manual scope](MASTER-PLAN.md#r19-modocs-comprehensive-user-manual)

The [R09 Linux Calc comparison](evidence/r09/linux-calc-baseline/) inspected raw formula, cached result, freeze panes, autofilter range, one conditional rule, chart series count and sheet protection flags after XLSX round trip. Packaged Windows editing and broader fidelity gates remain open.

The [Linux filter comparison](evidence/r09/linux-calc-filters/) lost frozen panes through XLS and ODS. ODS also changed two protection permissions on return to XLSX. The direct XLSX control passed. The [Windows engine proof](evidence/r09/windows-fa2bbc4/) separately retained the multiplication formula and cached result 42.

The [same-format pivot comparison](evidence/r09/linux-pivot-caption/) lost an explicitly stored Arabic grand-total caption while retaining its numeric totals. R09 pivot fidelity remains open.

After changing B2 to 10, the Linux XLSX filter retained the SUM formula, cached 16, chart ranges, conditional rule, filter, frozen pane and sheet protection. The native Windows edit and same-format save/reopen require both package outputs. [Independent inspection and output](evidence/r09/linux-feature-edit/)

The [da331a1 Setup and Portable outputs](evidence/r09/desktop-da331a1/) retained wrapped A1, the Arabic sheet name, formula, cached value and number format after XLTX creation. Both virtual print comparisons passed.

Release-matched Linux Calc preserved both frozen axes when saving a frozen XLS to another XLS and to XLSX through a live document. The earlier development engine lost the pane on the XLSX conversion. [Inputs and inspected outputs](evidence/r09/linux-xls-panes/)

The [release-matched controls](evidence/r09/linux-calc-controls/) include native before/after inspections for a chart, filter, conditional formatting and protected sheet through same-format XLS and ODS saves. Raw pivot conversions retained the numeric total and lost the explicit Arabic caption. Advanced binary-object admission in the shell remains open. [Windows failures for the preceding candidate](evidence/r09/desktop-42da173/) · [Latest operator handoff](HANDOFF.md)

At 6f89f44 the staged Windows XLSX retained the B2 edit, cached SUM result 16, chart series and updated chart cache, filter range, conditional rule, freeze panes and sheet protection. CSV and TSV exports matched both release-matched controls byte for byte. The staged suite stopped at the chart workbook's dirty-close prompt. Its saved-workbook evidence and the release-matched controller replay are available for comparison. [Staged Windows results](evidence/r09/staged-6f89f44/) · [Chart save regression](evidence/r09/linux-chart-save/)

The same staged Windows run reopened the BIFF8 fixture with both ROUND formulas and five aggregates intact. The cached results were 30, 16, 46, 23, 2, 16 and 30. Its separate frozen XLS retained B2 in the rich copy. The XLTX-derived workbook retained wrapped A1, B2 freeze and SUM=13. Independent text extraction found 16.00 in the ODS and XLS PDF exports. Installed, Portable and per-format print verification remain open. [Staged Windows outputs](evidence/r09/staged-6f89f44/)

In XLSX and ODS, Sheet tools can create a column chart from the selected category and data columns with headers. For two columns with distinct headers, the SUM pivot command creates a separate summary sheet. The release-matched protected-output replay retained each chart range and pivot on reopen. Both packaged GUI results remain open. [Reopened chart and pivot fixtures](evidence/r09/linux-chart-pivot-tools/)

Protected Linux exports produced one page for each of XLSX, XLTX, XLS, ODS, OTS, CSV and TSV. Independent extraction retained 13.00 for the templates and XLSX, 16.00 for the edited XLS and ODS, and the literal fields Edited, 00123, =1+2 and 007 from CSV and TSV. Each format now has a packaged virtual print and PDF export case with independent page, text and ink comparisons. [Seven PDF exports](evidence/r09/linux-format-pdf/) · [Windows close and selection evidence](evidence/r09/staged-80a43aa/)

BIFF8 now admits bounded cell comparison rules with a pattern fill. A real same-format edit kept the B2:B3 > 6 rule and green fill. Independent Poppler rendering showed the second fill after B3 changed to 12. The source, edited XLS, rich inspection copy and both renders are archived. [Conditional-format XLS results](evidence/r09/linux-xls-conditional/)

For BIFF8, local cross-sheet references and a passive worksheet AutoFilter now pass protected same-format edit/save/reopen. The edited filter retained A1:B3 and both leading-zero IDs. Updating the source value in a separate workbook recalculated the local range sum to 22 and the local cell reference times two to 24. [Filter outputs](evidence/r09/linux-xls-filter/) · [Cross-sheet outputs](evidence/r09/linux-xls-internal/)

The native BIFF8 chart control now passes through protected application preflight, save and reopen. B2=10 drove B4=16 and the chart cache held 10 and 6. Both sheet names, filter range, conditional comparison and Reference protection matched the incoming BIFF8 workbook. Creating a column chart through Sheet tools also produced a readable XLS. Windows now has a native edit/reopen and independent inspector for the same source. [BIFF8 workbooks and inspector](evidence/r09/linux-xls-chart/)

The [active-filter controls](evidence/r09/active-filter/) verify a stored Arabic text criterion and the hidden record after a protected edit, same-format save and native reopen in XLSX, ODS and bounded BIFF8 XLS on release-matched Linux.

The spreadsheet Windows rows summarize [Installed and Portable output](https://github.com/iegy/modocs/actions/runs/47365202840/artifacts/15858648097) at package source 251a67b with harness 25e0d67. All fourteen fixture/distribution pairs passed independent checks for Arabic text in export and print snapshots, embedded fonts with Unicode mappings, and printed ink at the Arabic word locations. Later [staged chart](https://github.com/iegy/modocs/actions/runs/47380886516/artifacts/15864777174) and [active filter](https://github.com/iegy/modocs/actions/runs/47381873620/artifacts/15862859840) results cover the respective BIFF8 changes. Native clients and physical printing remain R23.
