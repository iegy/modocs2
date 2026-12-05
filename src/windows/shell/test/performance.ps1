param([Parameter(Mandatory)][string]$Baseline, [Parameter(Mandatory)][string]$Candidate, [Parameter(Mandatory)][string]$Work, [switch]$Installed,
      [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$RebuiltBaselineSHA256)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$fixture = (Resolve-Path "$PSScriptRoot/../../../../tests/fixtures/windows-engine/writer.docx").Path
$expected = if ($Installed) { 'cfc3d4050a1a0905ef71702ed8ae346177987ad1518f4b21658e8e59d744ba0d' } else { 'b93552d385cb614d129cbbac6b161bf1428cb9e5a59ed21b70ba9a4a88655852' }
# A pinned-source rebuild has different installer timestamps and ZIP metadata.
# Its caller supplies the digest recorded immediately after that build.
if ($RebuiltBaselineSHA256) { $expected = $RebuiltBaselineSHA256 }
if ((Get-FileHash $Baseline).Hash -ne $expected) { throw 'R07 baseline mismatch' }
$evidence = New-Item -ItemType Directory -Path "$Work/samples" -Force
Get-CimInstance Win32_OperatingSystem | Select-Object Caption,BuildNumber,TotalVisibleMemorySize | ConvertTo-Json > "$evidence/os.json"
Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors | ConvertTo-Json > "$evidence/cpu.json"
Get-FileHash $fixture,$Baseline,$Candidate | Select-Object Path,Hash | ConvertTo-Json > "$evidence/inputs.json"
foreach ($version in 'R07','R07.1') {
    $package = if ($version -eq 'R07') { $Baseline } else { $Candidate }
    $dir = [IO.Path]::GetFullPath((Join-Path $Work $version))
    if (Test-Path -LiteralPath $dir) { throw "Use a fresh measurement directory: $dir" }
    $app = Join-Path $dir MoDocs
    if ($Installed) {
        $setup = Start-Process $package -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=`"$app`"" -PassThru -Wait
        if ($setup.ExitCode) { throw "$version setup failed ($($setup.ExitCode))" }
    } else {
        7z x $package "-o$dir" -bso0 -bsp0
    }
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 "/r:$app\MoDocs.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$app\MoDocs.GuiSmoke.exe" "$PSScriptRoot\Performance.cs"
    'scenario,elapsed_ms,tree_private_bytes,tree_cpu_ms,process_count' > "$evidence/$version.csv"
}
for ($i = 0; $i -lt 10; $i++) {
    $order = if ($i % 2 -eq 0) { 'R07','R07.1' } else { 'R07.1','R07' }
    foreach ($version in $order) {
        $proc = Start-Process "$Work/$version/MoDocs/MoDocs.GuiSmoke.exe" -ArgumentList "`"$evidence/$version.csv`" `"$fixture`"" -PassThru -NoNewWindow
        if (!$proc.WaitForExit(90000)) { $proc.Kill($true); throw "$version measurement timed out" }
        if ($proc.ExitCode) { throw "$version measurement failed ($($proc.ExitCode))" }
        $proc.Dispose()
    }
}
foreach ($version in 'R07','R07.1') { Remove-Item -LiteralPath "$Work/$version/MoDocs/MoDocs.GuiSmoke.exe" }
if ($Installed) {
    foreach ($version in 'R07.1','R07') {
        $uninstall = Start-Process "$Work/$version/MoDocs/unins000.exe" -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru
        if ($uninstall.ExitCode) { throw "$version uninstall failed ($($uninstall.ExitCode))" }
    }
}
