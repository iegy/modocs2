# R10 Arabic toolbar audit

## MoDocs workspace

The English-to-Arabic catalog supplies captions for the main toolbar and all three contextual menus. The source audit compared the reviewed revision `7f7857a` and the workspace candidate `7a43e33`. The packaged test checks the resulting caption, tooltip, accessible name and accessible description on the isolated Windows desktop.

| Control | Reviewed workspace | Candidate in Arabic |
| --- | --- | --- |
| Language switch | `English`, with the default tooltip behavior | `الإنجليزية`, with `تغيير لغة الواجهة` as tooltip and accessible description |
| New | `جديد`, with an automatic label tooltip | `جديد`, with `إنشاء مستند جديد (Ctrl+N)` as tooltip and `إنشاء مستند جديد` as accessible description |
| Open | `فتح…`, with an automatic label tooltip and the Windows default file picker title | `فتح…`, with `فتح مستند محلي (Ctrl+O)` as tooltip, `فتح مستند محلي` as accessible description, and `فتح…` as picker title |
| Save | `حفظ`, with an automatic label tooltip | `حفظ`, with `حفظ المستند الحالي (Ctrl+S)` as tooltip and `حفظ المستند الحالي` as accessible description |
| Format menu for DOCX, XLSX and PPTX | Localized caption and accessible name | `التنسيق` for Writer, `أدوات الورقة` for Calc, and `أدوات الشرائح` for Impress, with the same Arabic text exposed as the tooltip and accessible description |
| Tab close | A shared close action in the tab menu and a separate rail item | `×` beside each title. Its accessible name, description and tooltip read `إغلاق تبويب {اسم الملف}` |

The keyboard shortcuts, file names, format names and the Windows system text inside the file picker follow their existing sources.

## Embedded LibreOffice

The [before samples](before.tsv) come from the Arabic command-description service on release-matched LibreOffice 26.8.3.1 on Linux. The inventory inspected the visible native formatting toolbar in Writer and Calc and two toolbars in Impress. Each `MISSING` row records the command, affected field and observed English value. The unpatched upstream resources reported five English Writer fields covered by the existing MoDocs patch, and 17 Impress fields covered by this change. The default visible Calc toolbar had no field matching the English fallback rule. The [after samples](after.tsv) were collected after staging the resources and restarting the engine and have no remaining `MISSING` rows for that inventory.
