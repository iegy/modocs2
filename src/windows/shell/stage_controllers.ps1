param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Repo)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$controller = Join-Path $App 'controller'
$program = Join-Path $App 'runtime/program'
$arabicCatalog = Join-Path $program 'resource/ar/LC_MESSAGES/svx.mo'
$arabicRegistry = Join-Path $App 'runtime/share/registry/res/registry_ar.xcd'
foreach ($localeFile in $arabicCatalog, $arabicRegistry) {
    if (!(Test-Path -LiteralPath $localeFile -PathType Leaf)) { throw "Missing bundled Arabic UI resource: $localeFile" }
    Write-Host "Arabic Office UI resource $([IO.Path]::GetRelativePath($App, $localeFile)) SHA-256 $((Get-FileHash -LiteralPath $localeFile).Hash)"
}
$core = @(Get-ChildItem $program -Filter 'python-core-*' -Directory)
if ($core.Count -ne 1) { throw 'Expected the single bundled Python runtime' }
$python = Join-Path $core[0].FullName 'bin/python.exe'
$files = @(Get-ChildItem $controller -File -Filter '*.py')
if (!$files.Count) { throw 'Missing project controllers' }
$originalPath = $env:PATH
$originalPythonHome = $env:PYTHONHOME
$originalPythonPath = $env:PYTHONPATH
$originalUnoPath = $env:UNO_PATH
$originalUnoBootstrap = $env:URE_BOOTSTRAP
try {
    $env:PATH = "$program;$originalPath"
    $env:PYTHONHOME = $core[0].FullName
    $env:PYTHONPATH = "$program;$controller"
    $env:UNO_PATH = $program
    $env:URE_BOOTSTRAP = "vnd.sun.star.pathname:$(Join-Path $program 'fundamental.ini')"
    & $python -B -s "$PSScriptRoot/stage_writer_arabic.py" $arabicRegistry
    Write-Host "Localized Arabic Office registry SHA-256 $((Get-FileHash -LiteralPath $arabicRegistry).Hash)"
    & $python -B -s "$PSScriptRoot/stage_office_cache.py" $program (Join-Path $controller 'office-cache')
    foreach ($file in $files) {
        & $python -B -s -c 'import py_compile, sys; py_compile.compile(sys.argv[1], cfile=sys.argv[1]+"c", dfile=sys.argv[2], doraise=True)' $file.FullName $file.Name
        if (!(Test-Path -LiteralPath ($file.FullName + 'c'))) { throw 'Missing compiled controller' }
        Remove-Item -LiteralPath $file.FullName
    }
    # Fail the build, not the user's first PDF, if a binary wheel does not
    # match the bundled interpreter. Pillow and lxml are not shipped.
    & $python -B -s -c 'import sys, pikepdf, pypdfium2, olefile, fontTools.subset, pdf_secure, pdf_advanced; extra = sorted({m.split(".")[0] for m in sys.modules if m.split(".")[0] in ("PIL", "lxml")}); assert not extra, extra; print("PDF libraries", sys.version.split()[0], "pikepdf", pikepdf.__version__, "qpdf", pikepdf.__libqpdf_version__)'
    # The same gate for text recognition: the bundled interpreter finds the
    # bundled engine and turns a scanned page into a searchable PDF.
    $ocrCheck = Join-Path ([IO.Path]::GetTempPath()) ("modocs-ocr-check-" + [Guid]::NewGuid().ToString('N') + ".pdf")
    try {
        & $python -B -s -c 'import sys, ocr, pdf_view, pypdfium2 as pdfium; print("OCR engine", ocr.engine()[0]); r = ocr.ocr_pdf(sys.argv[1], sys.argv[2], "ara+eng"); d = pdfium.PdfDocument(sys.argv[2]); t = pdf_view.read_text(d[0]); assert "Offline" in t and r["recognized"] == 1, (r, t); print("OCR build check", r)' (Join-Path $Repo 'tests/fixtures/ocr/scan.pdf') $ocrCheck
    } finally {
        if (Test-Path -LiteralPath $ocrCheck) { Remove-Item -LiteralPath $ocrCheck }
    }
    # Mo Archive: the bundled archive.dll writes an AES-256 ZIP and a 7Z with
    # Arabic names, reads them back, and reads RAR5.
    & $python -B -s -c 'import sys, tempfile, pathlib, archive as a; d = pathlib.Path(tempfile.mkdtemp()); f = d / "ملف.txt"; f.write_text("نص MoDocs", encoding="utf-8"); a.create(d / "z.zip", [{"source": str(f)}], "zip", passphrase="سر"); a.create(d / "s.7z", [{"source": str(f)}], "7z"); assert a.describe(d / "z.zip")["encrypted"]; o = d / "o"; o.mkdir(); [a.extract(d / n, o, passphrase=p) for n, p in (("z.zip", "سر"), ("s.7z", None))]; got = sorted(x.read_text(encoding="utf-8") for x in o.rglob("*.txt")); assert got == ["نص MoDocs"] * 2, got; r = a.test(sys.argv[1]); print("Archive build check: AES ZIP, 7Z and RAR5", r, a._lib()[1].version_number())' (Join-Path $Repo 'tests/fixtures/archive/rar5-solid.rar')
} finally {
    $env:PATH = $originalPath
    $env:PYTHONHOME = $originalPythonHome
    $env:PYTHONPATH = $originalPythonPath
    $env:UNO_PATH = $originalUnoPath
    $env:URE_BOOTSTRAP = $originalUnoBootstrap
}
$sha = git -C $Repo rev-parse HEAD
"MoDocs MPL-2.0 sources for this build: https://github.com/iegy/modocs/tree/$sha" |
    Set-Content -Encoding ascii (Join-Path $App 'SOURCE.txt')
Get-ChildItem $controller -File -Recurse | Sort-Object FullName | ForEach-Object {
    $relative = [IO.Path]::GetRelativePath($controller, $_.FullName)
    "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $relative"
} | Set-Content -Encoding ascii (Join-Path $App 'controller.sha256')
