param([Parameter(Mandatory)][string]$Work, [switch]$OnTestDesktop, [switch]$ServerSmoke)
$ErrorActionPreference = 'Stop'
$Work = [IO.Path]::GetFullPath($Work)
$os = Get-CimInstance Win32_OperatingSystem
$cpu = @(Get-CimInstance Win32_Processor)
if (!$cpu.Count -or @($cpu | Where-Object Architecture -ne 9).Count -or ![Environment]::Is64BitProcess) {
    throw 'This test requires a native x64 machine and a 64-bit PowerShell 7 session.'
}
if ($ServerSmoke) {
    if ($os.ProductType -eq 1) { throw 'Server smoke requires Windows Server.' }
} elseif ($os.ProductType -ne 1 -or $os.Version -notlike '10.0.*' -or [int]$os.BuildNumber -lt 10240) {
    throw 'Client acceptance requires a Windows 10 or 11 x64 workstation.'
}
if (!$OnTestDesktop) {
    if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Run with 64-bit PowerShell 7.' }
    foreach ($dir in 'portable', 'installed', 'gui') {
        if (Test-Path -LiteralPath (Join-Path $Work $dir)) { throw "Use a fresh work directory; $dir exists." }
    }
    Get-Command 7z -ErrorAction Stop | Out-Null
    $evidence = New-Item -ItemType Directory -Path (Join-Path $Work 'gui')
    $role = if ($ServerSmoke) { 'Server smoke' } else { 'Client acceptance' }
    "$role | $($os.Caption) | build $($os.BuildNumber) | native x64 | session $((Get-Process -Id $PID).SessionId)" |
        Tee-Object (Join-Path $evidence.FullName 'host.txt')
    Add-Type -Path "$PSScriptRoot\ClientDesktop.cs"
    $status = [ClientDesktop]::Run((Get-Process -Id $PID).Path, $PSCommandPath, $Work, [bool]$ServerSmoke)
    if ($status -ne 0) { throw "Windows client smoke failed ($status); see the GUI artifact" }
    "Isolated desktop test exited 0 and the input desktop was restored." | Tee-Object (Join-Path $evidence.FullName 'desktop.txt')
    return
}
$packages = Join-Path $Work 'packages'
$app = Join-Path $Work 'installed'
$evidence = Join-Path $Work 'gui'
$manifest = Get-Content "$packages/SHA256SUMS"
foreach ($name in 'MoDocs-portable-x64.zip','MoDocs-setup-x64.exe') {
    $digest = (Get-FileHash -LiteralPath (Join-Path $packages $name)).Hash.ToLowerInvariant()
    if (@($manifest | Where-Object { $_ -ceq "$digest  $name" }).Count -ne 1) { throw "Package digest mismatch: $name" }
    "$digest  $name" | Out-File -Encoding ascii -Append "$evidence/verified-SHA256SUMS"
}
$fixture = (Resolve-Path "$PSScriptRoot/../../../../tests/fixtures/windows-engine/writer.docx").Path
$portableDir = Join-Path $Work portable
7z x "$packages/MoDocs-portable-x64.zip" "-o$portableDir" -bso0 -bsp0
if ($LASTEXITCODE) { throw 'Portable extraction failed' }
$association = 'HKCU:\Software\Classes\iegy.MoDocs.Document\shell\open\command'
$userChoice = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.docx\UserChoice'
$priorChoice = (Get-ItemProperty $userChoice -ErrorAction SilentlyContinue).ProgId
$tasks = if ($ServerSmoke) { '/TASKS=associations' } else { '' }
$setup = Start-Process "$packages\MoDocs-setup-x64.exe" -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART $tasks /DIR=`"$app`" /LOG=`"$evidence\installer.log`"" -Wait -PassThru
if ($setup.ExitCode -ne 0) { throw "Installer failed ($($setup.ExitCode))" }
$group = "MoDocs-R05-$([guid]::NewGuid())"
$disabled = @(Get-NetFirewallProfile | Where-Object Enabled -eq 'False' | Select-Object -ExpandProperty Name)
try {
    if ($ServerSmoke) {
        $command = (Get-Item -LiteralPath $association).GetValue('')
        if ($command -ne ('"' + $app + '\MoDocs.exe" "%1"')) { throw 'Incorrect Default apps command' }
        if ((Get-ItemProperty $userChoice -ErrorAction SilentlyContinue).ProgId -ne $priorChoice) { throw 'Default app choice changed' }
        'Opt-in application registered; existing Windows user choice preserved.' | Tee-Object "$evidence/associations.txt"
    }
    if ($disabled) { Set-NetFirewallProfile -Profile $disabled -Enabled True }
    $portableApp = Join-Path $Work 'portable/MoDocs'
    $binaries = @(Get-ChildItem -LiteralPath $app,$portableApp -Recurse -File | Where-Object {
        $_.Extension -eq '.exe' -or $_.Name -eq 'soffice.bin'
    })
    $images = @($binaries.FullName) + @((Join-Path $app 'MoDocs.GuiSmoke.exe'), (Join-Path $portableApp 'MoDocs.GuiSmoke.exe'))
    foreach ($binary in $images) {
        New-NetFirewallRule -DisplayName "$group $binary" -Group $group -Program $binary `
            -Profile Any -Direction Outbound -Action Block | Out-Null
    }
    $rules = @(Get-NetFirewallRule -PolicyStore ActiveStore -Group $group | Where-Object Enabled -eq 'True')
    if (!$rules.Count -or $rules.Count -ne $images.Count) { throw 'Missing active offline rules' }
    "$($rules.Count) outbound block rules for both package trees and their GUI harnesses" | Tee-Object "$evidence\offline.txt"
    if ($ServerSmoke -and ($env:MODOCS_R10_CLOSE_PROBE -eq 'true' -or $env:MODOCS_WEB_RECOVERY -eq 'true')) {
        $failures = @()
        foreach ($test in @(@{App=$portableApp; Kind='portable'},@{App=$app; Kind='installed'})) {
            if ($env:MODOCS_WEB_RECOVERY -eq 'true') {
                try { & "$PSScriptRoot/workspace/run.ps1" -App $test.App -Evidence "$evidence/web-$($test.Kind)" -WebRecoveryOnly }
                catch { $failures += "$($test.Kind): $_" }
                continue
            }
            $folder = Join-Path $evidence "slide-close-$($test.Kind)"
            try { & "$PSScriptRoot/workspace/run.ps1" -App $test.App -Evidence $folder -SlideCloseOnly }
            catch { $failures += "$($test.Kind): $_" }
        }
        if ($failures.Count) { throw ($failures -join '; ') }
        return
    }
    if ($ServerSmoke -and $env:MODOCS_R10_LEGACY_WRITER -eq 'true') {
        $failures = @()
        $env:MODOCS_WRITER_TEST_MEMORY = 'standard'
        foreach ($test in @(@{App=$app; Kind='installed'},@{App=$portableApp; Kind='portable'})) {
            try {
                & "$PSScriptRoot/workspace/run.ps1" -App $test.App -Evidence "$evidence/legacy-$($test.Kind)" -LegacyWriterProbe
            } catch { $failures += "$($test.Kind): $_" }
        }
        if ($failures.Count) { throw ($failures -join '; ') }
        return
    }
    if ($env:MODOCS_R13_BATCH -eq 'true') {
        $failures = @()
        foreach ($test in @(@{App=$app; Kind='installed'},@{App=$portableApp; Kind='portable'})) {
            # The 100-document measurement runs once, on the portable copy.
            $env:MODOCS_AUTOMATION_SCALE = if ($test.Kind -eq 'portable') { 'true' } else { 'false' }
            try { & "$PSScriptRoot/workspace/run.ps1" -App $test.App -Evidence "$evidence/batch-$($test.Kind)" -BatchOnly }
            catch { $failures += "$($test.Kind): $_" }
        }
        Remove-Item Env:MODOCS_AUTOMATION_SCALE -ErrorAction SilentlyContinue
        if ($failures.Count) { throw ($failures -join '; ') }
        return
    }
    if ($env:MODOCS_R11_PDF -eq 'true') {
        $failures = @()
        # Short-lived self-signed certificate for the R12 digital-signature check;
        # its private key never leaves this runner and is deleted afterwards.
        $signer = New-SelfSignedCertificate -Subject 'CN=MoDocs Test Signer' -CertStoreLocation 'Cert:\CurrentUser\My' `
            -KeyUsage DigitalSignature, NonRepudiation -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 `
            -Provider 'Microsoft Enhanced RSA and AES Cryptographic Provider' -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddDays(1)
        try {
            foreach ($test in @(@{App=$app; Kind='installed'},@{App=$portableApp; Kind='portable'})) {
                try { & "$PSScriptRoot/workspace/run.ps1" -App $test.App -Evidence "$evidence/pdf-$($test.Kind)" -PdfOnly }
                catch { $failures += "$($test.Kind): $_" }
            }
        } finally { Remove-Item "Cert:\CurrentUser\My\$($signer.Thumbprint)" -DeleteKey -ErrorAction SilentlyContinue }
        if ($failures.Count) { throw ($failures -join '; ') }
        return
    }
    if ($env:MODOCS_R10_LANGUAGE_SWITCH -eq 'true') {
        $failures = @()
        foreach ($test in @(@{App=$app; Kind='installed'},@{App=$portableApp; Kind='portable'})) {
            foreach ($memory in 'standard','low') {
                $env:MODOCS_R10_LANGUAGE_MEMORY = $memory
                try {
                    & "$PSScriptRoot/workspace/run.ps1" -App $test.App -Evidence "$evidence/language-$($test.Kind)-$memory" -LanguageOnly
                } catch {
                    if ($_.Exception.Message -like '*with a language-close watchdog report') { throw }
                    $failures += "$($test.Kind)/${memory}: $_"
                }
            }
        }
        if ($failures.Count) { throw ($failures -join '; ') }
        return
    }
    $inlineClose = $env:MODOCS_R10_TAB_CLOSE -eq 'true'
    if ($ServerSmoke -and ($inlineClose -or $env:MODOCS_R073_LAYOUT_BASELINE -eq 'true')) {
        $results = @()
        $languages = if ($inlineClose) { 'ar' } else { 'en','ar' }
        $palettes = if ($inlineClose) { 'ocean' } else { 'ocean','violet' }
        foreach ($distribution in @(@{App=$app; Name='installed'},@{App=$portableApp; Name='portable'})) {
            foreach ($language in $languages) {
                foreach ($palette in $palettes) {
                    $env:MODOCS_TAB_START_LANGUAGE = $language
                    $env:MODOCS_TAB_START_PALETTE = $palette
                    $case = "$($distribution.Name)-$language-$palette"
                    $directory = Join-Path $evidence $case
                    $result = 'passed'
                    try { & "$PSScriptRoot/workspace/run.ps1" -App $distribution.App -Evidence $directory -LayoutOnly }
                    catch {
                        $result = 'failed'
                        New-Item -ItemType Directory -Path $directory -Force | Out-Null
                        $_ | Out-String | Set-Content "$directory/run-error.txt"
                    }
                    $results += [pscustomobject]@{ Distribution=$distribution.Name; StartupLanguage=$language; Palette=$palette; Result=$result }
                }
            }
        }
        $results | Export-Csv -LiteralPath "$evidence/layout-cases.csv" -NoTypeInformation
        if ($inlineClose) {
            $failed = @($results | Where-Object Result -eq 'failed')
            if ($failed.Count) { throw "Inline tab layout failed in $($failed.Distribution -join ', ')" }
        }
        return
    }
    $workspaceFailures = @()
    if (!$ServerSmoke -or $env:MODOCS_R08_SCOPED -ne 'true') {
        & "$PSScriptRoot/portable.ps1" -Work $Work -Fixture $fixture
        $prior = Join-Path $Work previous-gui
        $reuseMixed = $ServerSmoke -and $env:MODOCS_R073_VISUAL -eq 'true' -and (Test-Path "$prior/verified-SHA256SUMS")
        if ($reuseMixed) {
            $reuseMixed = -not (Compare-Object (Get-Content "$prior/verified-SHA256SUMS") (Get-Content "$evidence/verified-SHA256SUMS"))
        }
        foreach ($test in @(@{App=$portableApp; Kind='portable'},@{App=$app; Kind='installed'})) {
            $folder = "mixed-$($test.Kind)"
            $priorLog = Join-Path $prior "$folder/mixed.log"
            $samples = Join-Path $prior "$folder/mixed-timings.csv"
            if ($reuseMixed -and (Test-Path $priorLog) -and (Test-Path $samples) -and
                (Select-String -LiteralPath $priorLog -SimpleMatch 'PASS 100 mixed open/close cycles, cancellation and controller-loss isolation') -and
                (Select-String -LiteralPath $priorLog -SimpleMatch 'PASS shutdown during XLSX print') -and
                @(Import-Csv -LiteralPath $samples).Count -eq 100) {
                Copy-Item -LiteralPath "$prior/$folder" -Destination "$evidence/$folder" -Recurse
                "Reused the passing $folder results for the exact Setup and Portable digests." | Tee-Object -Append "$evidence/reused-desktop-evidence.txt"
            } else {
                try { & "$PSScriptRoot/workspace/run.ps1" -App $test.App -Evidence (Join-Path $evidence $folder) -MixedOnly }
                catch { $workspaceFailures += "${folder}: $_" }
            }
        }
        if ($ServerSmoke) {
            & "$PSScriptRoot\workspace\run.ps1" -App $app -Evidence (Join-Path $evidence template-close) -TemplateOnly
        }
        & "$PSScriptRoot\run.ps1" -App $app -Evidence $evidence
        if ($ServerSmoke) {
            if ($env:MODOCS_R073_VISUAL -eq 'true') {
                foreach ($test in @(@{App=$app; Folder='workspace'},@{App=$portableApp; Folder='workspace-portable'})) {
                    try { & "$PSScriptRoot\workspace\run.ps1" -App $test.App -Evidence (Join-Path $evidence $test.Folder) }
                    catch { $workspaceFailures += "$($test.Folder): $_" }
                }
            } else {
                & "$PSScriptRoot\workspace\run.ps1" -App $app -Evidence (Join-Path $evidence workspace)
            }
        }
    }
    $writerFailures = @()
    $previousWriterMemory = $env:MODOCS_WRITER_TEST_MEMORY
    try {
        foreach ($writer in @(@{App = $portableApp; Kind = 'portable'; Memory = 'low'}, @{App = $app; Kind = 'installed'; Memory = 'standard'})) {
            $env:MODOCS_WRITER_TEST_MEMORY = $writer.Memory
            try { & "$PSScriptRoot/workspace/run.ps1" -App $writer.App -Evidence (Join-Path $evidence "writer-$($writer.Kind)") -WriterOnly }
            catch { $writerFailures += "$($writer.Kind) Writer tests: $_" }
        }
    } finally { $env:MODOCS_WRITER_TEST_MEMORY = $previousWriterMemory }
    if ($workspaceFailures.Count -or $writerFailures.Count) { throw (($workspaceFailures + $writerFailures) -join '; ') }
    $prefixes = @((Join-Path $Work 'portable/MoDocs'), $app) | ForEach-Object { [IO.Path]::GetFullPath($_) + '\' }
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        $remaining = @(Get-CimInstance Win32_Process | Where-Object {
            $path = $_.ExecutablePath
            $path -and ($path.StartsWith($prefixes[0], 'OrdinalIgnoreCase') -or $path.StartsWith($prefixes[1], 'OrdinalIgnoreCase'))
        })
        if ($remaining.Count) { Start-Sleep -Milliseconds 200 }
    } while ($remaining.Count -and [DateTime]::UtcNow -lt $deadline)
    $remaining | Select-Object Name,ProcessId | ConvertTo-Json -AsArray > "$evidence/remaining-processes.json"
    if ($remaining.Count) { throw 'A packaged application or engine process survived shutdown' }
    'No executable from either package remained after close.' > "$evidence/cleanup.txt"

} finally {
    Remove-NetFirewallRule -Group $group -ErrorAction SilentlyContinue
    if ($disabled) { Set-NetFirewallProfile -Profile $disabled -Enabled False }
    $uninstall = Start-Process "$app\unins000.exe" -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru
    if ($uninstall.ExitCode -ne 0 -or (Test-Path "$app\MoDocs.exe")) { throw 'Uninstall failed' }
    if ($ServerSmoke -and (Test-Path $association)) { throw 'Association command survived uninstall' }
}
