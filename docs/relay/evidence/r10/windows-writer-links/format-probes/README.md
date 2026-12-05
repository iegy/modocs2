# Offline web link format probes

Tested with the preflight code at a727739. Each package contains an explicit https://www.iegy.net/ hyperlink. These probes exercise local package inspection. The Windows GUI evidence for typed URLs is recorded separately in the parent directory.

| Format | Source | Preflight result |
| --- | --- | --- |
| DOCX | LibreOfficeDev 26.8.0.0.alpha0 Writer export from flat ODF | Accepted |
| ODT | Same Writer export | Accepted |
| XLSX | openpyxl cell hyperlink | External relationship |
| ODS | Versioned budget.ods fixture with a text link in the first paragraph | External or unresolved ODF link |
| PPTX | python-pptx text run hyperlink | External relationship |
| ODP | Versioned impress.odp fixture with a text link in the first paragraph | External or unresolved ODF link |

From the repository root, run the following to verify the exact inputs and repeat the six checks.

```sh
(cd docs/relay/evidence/r10/windows-writer-links/format-probes && sha256sum -c SHA256SUMS)
PYTHONPATH=src/foundation:src/windows/shell python3 - <<'PY'
from pathlib import Path
from office_input import check_package, ExternalLinkError
from writer_input import check_odf

for path in sorted(Path("docs/relay/evidence/r10/windows-writer-links/format-probes").glob("source.*")):
    try:
        (check_odf if path.suffix.startswith(".od") else check_package)(path)
        accepted = True
    except ExternalLinkError as error:
        print(path.name, error)
        accepted = False
    assert accepted == (path.suffix in {".docx", ".odt"}), path.name
PY
```
