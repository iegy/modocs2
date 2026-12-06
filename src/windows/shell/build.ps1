param([Parameter(Mandatory)][string]$Work, [string]$VerifiedPortable)
$ErrorActionPreference = 'Stop'
$Work = [IO.Path]::GetFullPath($Work)
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path "$PSScriptRoot\..\..\..").Path
$app = Join-Path $Work 'MoDocs'
$out = Join-Path $Work 'packages'
New-Item -ItemType Directory -Path "$app\controller", $out | Out-Null
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/WPF"
& $csc "/r:$wpf/WindowsBase.dll" "/r:$wpf/PresentationCore.dll" /r:System.Xaml.dll /r:System.Security.dll /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/win32icon:$repo\brand\modocs-icon.ico" "/win32manifest:$PSScriptRoot\shell.manifest" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll "/out:$app\MoDocs.exe" "$PSScriptRoot\OperationJournal.cs" "$PSScriptRoot\LocalDiagnostics.cs" "$PSScriptRoot\Printing.cs" "$PSScriptRoot\PdfPrintDocument.cs" "$PSScriptRoot\Recovery.cs" "$PSScriptRoot\PdfViewer.cs" "$PSScriptRoot\PdfPages.cs" "$PSScriptRoot\PdfAdvanced.cs" "$PSScriptRoot\BatchTools.cs" "$PSScriptRoot\BatchImages.cs" "$PSScriptRoot\AutomationTools.cs" "$PSScriptRoot\AutomationSchedule.cs" "$PSScriptRoot\ScanTools.cs" "$PSScriptRoot\ArchiveTools.cs" "$PSScriptRoot\TextFiles.cs" "$PSScriptRoot\TextView.cs" "$PSScriptRoot\ImageViewer.cs" "$PSScriptRoot\DocumentHost.cs" "$PSScriptRoot\DocumentCanvas.cs" "$PSScriptRoot\ArabicRibbon.cs" "$PSScriptRoot\WorkspaceText.cs" "$PSScriptRoot\WorkspaceTheme.cs" "$PSScriptRoot\WorkspaceChrome.cs" "$PSScriptRoot\WorkspaceTabs.cs" "$PSScriptRoot\WorkspaceView.cs" "$PSScriptRoot\WriterTools.cs" "$PSScriptRoot\Workspace.cs" "$PSScriptRoot\Shell.cs" "$PSScriptRoot\EditorBridge.cs"
$wheel = Join-Path $Work 'pdfium.zip'
curl.exe --fail --location --silent --show-error --retry 4 --retry-delay 5 --retry-all-errors --connect-timeout 30 --max-time 120 --output $wheel 'https://files.pythonhosted.org/packages/5d/99/a37b6b902457569468ed5908c94e56cb6c4032541f02cf89f723d42a9148/pypdfium2-5.13.0-py3-none-win_amd64.whl'
if ((Get-FileHash $wheel).Hash -ne '47dcca2a8d507b5fd24f94c3c9d48fb379430f097bc20f01beff6c963ffbcedb') { throw 'Unexpected PDFium wheel digest' }
Expand-Archive $wheel "$app/controller"
$oleWheel = Join-Path $Work 'olefile.zip'
curl.exe --fail --location --silent --show-error --retry 4 --retry-delay 5 --retry-all-errors --connect-timeout 30 --max-time 120 --output $oleWheel 'https://files.pythonhosted.org/packages/17/d3/b64c356a907242d719fc668b71befd73324e47ab46c8ebbbede252c154b2/olefile-0.47-py2.py3-none-any.whl'
if ((Get-FileHash $oleWheel).Hash -ne '543c7da2a7adadf21214938bb79c83ea12b473a4b6ee4ad4bf854e7715e13d1f') { throw 'Unexpected olefile wheel digest' }
Expand-Archive $oleWheel "$app/controller"
# R12: qpdf through pikepdf (protection, cleaning, compression, signature preparation).
# Binary wheels must match the Office runtime's bundled Python (python-core-3.13);
# stage_controllers.ps1 imports them with that interpreter before packaging.
foreach ($pin in @(
    @{Name='pikepdf'; Url='https://files.pythonhosted.org/packages/ba/b6/1b30744dd630aa22f7c83dcdfd66cd06559db702e2a7060ebe996d97a3d3/pikepdf-10.18.4-cp313-cp313-win_amd64.whl'; Hash='7127d98849412d9bdde2c7c0243abce22562a2a8cb92af6bf92f14e4d9755db6'},
    @{Name='packaging'; Url='https://files.pythonhosted.org/packages/ba/7b/5504f91c9c2733f693d7759e50ede5d27119d4da7e5836c46d3b5ff81d56/packaging-26.4-py3-none-any.whl'; Hash='81383611a09c1bc0b08b76e0fd5829d7c6824c65b27a6aee339da133f4233ea2'},
    @{Name='libarchive-c'; Url='https://files.pythonhosted.org/packages/88/3f/ff00c588ebd7eae46a9d6223389f5ae28a3af4b6d975c0f2a6d86b1342b9/libarchive_c-5.3-py3-none-any.whl'; Hash='651550A6EC39266B78F81414140A1E04776C935E72DFC70F1D7C8E0A3672FFBA'},
    @{Name='fonttools'; Url='https://files.pythonhosted.org/packages/43/ef/3575cacafe63d7d78b639e815bb3637cd0a66c6365efc5aed636a92cdb12/fonttools-4.69.1-py3-none-any.whl'; Hash='20e9dfac71694d9eeae48bb53c877bdf43b914794d69a769940728a1929cc835'})) {
    $pinned = Join-Path $Work "$($pin.Name).zip"
    curl.exe --fail --location --silent --show-error --retry 4 --retry-delay 5 --retry-all-errors --connect-timeout 30 --max-time 120 --output $pinned $pin.Url
    if ((Get-FileHash $pinned).Hash -ne $pin.Hash) { throw "Unexpected $($pin.Name) wheel digest" }
    Expand-Archive $pinned "$app/controller"
}
Copy-Item "$PSScriptRoot\shared_office.py","$PSScriptRoot\office_profile.py","$PSScriptRoot\pdf_view.py","$PSScriptRoot\pdf_pages.py","$PSScriptRoot\pdf_secure.py","$PSScriptRoot\pdf_advanced.py","$PSScriptRoot\batch_engine.py","$PSScriptRoot\batch_worker.py","$PSScriptRoot\recipe.py","$PSScriptRoot\ocr.py","$PSScriptRoot\archive.py","$PSScriptRoot\editor_trace.py","$PSScriptRoot\arabic_tools.py","$PSScriptRoot\slide_arabic.py","$PSScriptRoot\calc_pivot.py","$PSScriptRoot\calc_table.py","$PSScriptRoot\binary_sheet.py","$PSScriptRoot\binary_slides.py","$PSScriptRoot\delimited.py","$PSScriptRoot\editor.py","$PSScriptRoot\export_service.py","$repo\src\windows\office\adapter.py","$repo\src\foundation\office_queue.py","$PSScriptRoot\session_files.py","$PSScriptRoot\writer_input.py","$repo\src\windows\office\worker.py","$repo\src\foundation\office_input.py" "$app\controller\"
Copy-Item "$repo\LICENSE","$PSScriptRoot\NOTICE.txt","$PSScriptRoot\QUICKSTART.txt" $app

if ($VerifiedPortable) {
    # Only import the app-local runtime from the accepted R05 x64 producer.
    # All shell/controller code above is compiled or copied from this checkout.
    if ((Get-FileHash -LiteralPath $VerifiedPortable).Hash -ne '70f4e89745f446a872606b8f5b4f0ba30858083b5e874580149b798e4a33907f') {
        throw 'Unexpected R05 portable SHA-256'
    }
    7z x $VerifiedPortable "-o$Work" 'MoDocs/runtime/*' -bso0 -bsp0
    if (!(Test-Path "$app/runtime/program/soffice.exe") -or !(Test-Path "$app/runtime/LICENSE.html")) {
        throw 'Incomplete verified runtime'
    }
    & "$PSScriptRoot/stage_ocr.ps1" -App $app -Work $Work -Cache $env:MODOCS_VCPKG_CACHE
    & "$PSScriptRoot/stage_archive.ps1" -App $app -Work $Work -Cache $env:MODOCS_VCPKG_CACHE
    & "$PSScriptRoot/stage_controllers.ps1" -App $app -Repo $repo
    return
}
$msi = Join-Path $Work 'LibreOffice_26.8.3_Win_x86-64.msi'
curl.exe --fail --location --silent --show-error --retry 4 --retry-delay 5 --retry-all-errors --connect-timeout 30 --max-time 300 --output $msi "https://download.documentfoundation.org/libreoffice/stable/26.8.3/win/x86_64/LibreOffice_26.8.3_Win_x86-64.msi"
if ((Get-FileHash $msi).Hash -ne '0e6918c273eabbdbbd800ee0dacbbf130a14c13c2e4cec861b06dd59e015bf94') { throw 'Unexpected MSI digest' }
$sig = Get-AuthenticodeSignature $msi
if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'The Document Foundation') { throw 'Unexpected MSI signer' }
$layout = Join-Path $Work 'layout'
$extract = Start-Process msiexec.exe -ArgumentList "/a `"$msi`" /qn TARGETDIR=`"$layout`"" -Wait -PassThru
if ($extract.ExitCode) { throw "Extraction failed ($($extract.ExitCode))" }
$exe = @(Get-ChildItem $layout -Filter soffice.exe -Recurse -File)
if ($exe.Count -ne 1) { throw 'Incomplete runtime layout' }
$runtime = $exe[0].Directory.Parent.FullName
Move-Item $runtime "$app\runtime"
$embeddedMsi = Join-Path "$app\runtime" (Split-Path $msi -Leaf)
if (Test-Path $embeddedMsi) { Remove-Item -LiteralPath $embeddedMsi }
if (!(Test-Path "$app\runtime\LICENSE.html")) { throw 'Missing upstream notices' }

& "$PSScriptRoot/stage_ocr.ps1" -App $app -Work $Work -Cache $env:MODOCS_VCPKG_CACHE
& "$PSScriptRoot/stage_archive.ps1" -App $app -Work $Work -Cache $env:MODOCS_VCPKG_CACHE
& "$PSScriptRoot/stage_controllers.ps1" -App $app -Repo $repo
