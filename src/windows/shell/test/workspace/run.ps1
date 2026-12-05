param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Evidence, [switch]$TemplateOnly, [switch]$MixedOnly, [switch]$WriterOnly, [switch]$LayoutOnly, [switch]$SheetsOnly, [switch]$SlideCloseOnly, [switch]$WebRecoveryOnly, [switch]$LegacyWriterProbe, [switch]$LanguageOnly, [switch]$PdfOnly, [switch]$BatchOnly)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
New-Item -ItemType Directory -Force $Evidence | Out-Null
if ($TemplateOnly) {
    $program = Join-Path $App 'runtime/program'
    $pythonCore = @(Get-ChildItem $program -Directory -Filter 'python-core-*')
    if ($pythonCore.Count -ne 1) { throw 'Missing unique app-local Python runtime' }
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $pythonCore[0].FullName 'bin/python.exe'))
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $program
    $start.Environment['PYTHONHOME'] = $pythonCore[0].FullName
    $start.Environment['PYTHONPATH'] = $program
    $start.Environment['UNO_PATH'] = $program
    $start.Environment['URE_BOOTSTRAP'] = "vnd.sun.star.pathname:$(Join-Path $program 'fundamental.ini')"
    $start.Environment['PATH'] = "$program;$env:PATH"
    foreach ($arg in '-B','-s',"$PSScriptRoot/frame_close_test.py",(Join-Path $App 'controller')) {
        $start.ArgumentList.Add($arg)
    }
    $guards = [Diagnostics.Process]::Start($start)
    try {
        if (!$guards.WaitForExit(30000)) { $guards.Kill($true); throw 'Frame close guard tests timed out' }
        if ($guards.ExitCode -ne 0) { throw "Frame close guard tests failed ($($guards.ExitCode))" }
    } finally { $guards.Dispose() }
}
$runner = Join-Path $App 'MoDocs.GuiSmoke.exe'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /platform:x64 /codepage:65001 /target:exe "/out:$runner" "/r:$App\MoDocs.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:Accessibility.dll /r:System.Security.dll /r:System.Management.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Xml.Linq.dll "$PSScriptRoot\WorkspaceSmoke.cs" "$PSScriptRoot\..\NativeKeyboard.cs"
$fixtures = (Resolve-Path "$PSScriptRoot/../../../../../tests/fixtures/windows-engine").Path
$phases = if ($WriterOnly -and $env:MODOCS_R08_SCOPED -ceq 'true') {
    # Editing and image insertion passed on both distributions. Isolate the preview rendering change.
    'writer-print'
} elseif ($LegacyWriterProbe) {
    'writer-legacy-rtf','writer-legacy-doc','writer-legacy-rtf-repeat-2','writer-legacy-rtf-repeat-3','writer-legacy-after-mixed'
} elseif ($SheetsOnly) {
    'sheets'
} elseif ($WebRecoveryOnly) {
    'web-docx-control','web-docx-link','web-odt-control','web-odt-link'
} elseif ($SlideCloseOnly) {
    'slide-case-a','slide-case-b','slide-case-c','slide-case-readback','slide-arabic','slide-arabic-pptx','slide-close'
} elseif ($PdfOnly) {
    'pdf-edit'
} elseif ($BatchOnly) {
    'batch'
    if ($env:MODOCS_AUTOMATION_SCALE -eq 'true') { 'automation-scale' }
} elseif ($LanguageOnly) {
    'language-en','language-restart-ar','language-ar','language-restart-en'
} elseif ($LayoutOnly) {
    'tab-layout'
} elseif ($WriterOnly) {
    'writer-odt','writer-image','writer-print','writer-rtf','writer-doc','writer-templates'
} elseif ($MixedOnly) {
    'mixed'
} elseif ($TemplateOnly) {
    'immediate-close','template-close'
} else {
    'workspace','restart'
}
$previousTrace = $env:MODOCS_GUI_DIAGNOSTICS
$failed = @()
try {
    foreach ($phase in $phases) {
        $folder = if ($WriterOnly -or $WebRecoveryOnly -or $SlideCloseOnly -or $LegacyWriterProbe -or $LanguageOnly -or $PdfOnly -or $BatchOnly) {
            (New-Item -ItemType Directory -Path (Join-Path $Evidence $phase)).FullName
        } else { $Evidence }
        if ($phase -eq 'immediate-close') { Remove-Item Env:MODOCS_GUI_DIAGNOSTICS -ErrorAction SilentlyContinue }
        else { $env:MODOCS_GUI_DIAGNOSTICS = $folder }
        $started = Get-Date
        $process = Start-Process $runner -ArgumentList "$phase `"$folder`" `"$fixtures`"" -NoNewWindow -PassThru -RedirectStandardOutput "$folder/$phase.log" -RedirectStandardError "$folder/$phase-error.log"
        $completed = $process.WaitForExit($(if ($MixedOnly -or $phase -eq 'writer-legacy-after-mixed') { 360000 } elseif ($LanguageOnly) { 60000 } elseif ($phase -eq 'automation-scale') { 900000 } elseif ($BatchOnly) { 420000 } else { 150000 }))
        if (!$completed) { $process.Kill($true); $process.WaitForExit() }
        if (Test-Path "$folder/engine.jsonl") { Get-Content "$folder/engine.jsonl" }
        Get-Content "$folder/$phase.log","$folder/$phase-error.log"
        if (!$completed) {
            if ($LanguageOnly -and (Test-Path "$folder/language-close-watchdog.txt")) {
                if (Test-Path "$folder/language-close-stack.txt") { Get-Content "$folder/language-close-stack.txt" }
                throw "$phase timed out with a language-close watchdog report"
            }
            if (!$WriterOnly -and !$WebRecoveryOnly -and !$SlideCloseOnly -and !$LegacyWriterProbe -and !$LanguageOnly -and !$PdfOnly -and !$BatchOnly) { throw "$phase timed out" }
            $failed += "$phase timed out"
            continue
        }
        if ($process.ExitCode -ne 0) {
            $errors = Get-WinEvent -FilterHashtable @{LogName='Application'; Id=1000; StartTime=$started} -ErrorAction SilentlyContinue
            foreach ($event in $errors) {
                $fields = @{}
                foreach ($entry in ([xml]$event.ToXml()).Event.EventData.Data) { $fields[$entry.Name] = $entry.'#text' }
                if ($fields.AppName -in 'soffice.bin','soffice.exe') {
                    "Windows application error: $($fields.AppName) module=$($fields.ModuleName) code=$($fields.ExceptionCode) offset=$($fields.FaultingOffset)" |
                        Tee-Object -Append "$folder/native-error.log"
                }
            }
            if (!$WriterOnly -and !$WebRecoveryOnly -and !$SlideCloseOnly -and !$LegacyWriterProbe -and !$LanguageOnly -and !$PdfOnly -and !$BatchOnly) { throw "$phase failed ($($process.ExitCode))" }
            $failed += "$phase exited $($process.ExitCode)"
        }
    }
    if ($failed.Count) { throw ($failed -join ', ') }
} finally {
    $env:MODOCS_GUI_DIAGNOSTICS = $previousTrace
    Remove-Item -LiteralPath $runner
}
