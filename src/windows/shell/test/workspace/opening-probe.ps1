param([Parameter(Mandatory)][string]$Baseline, [string]$Candidate,
      [Parameter(Mandatory)][string]$Evidence, [ValidateRange(1,10)][int]$Samples = 3,
      [ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$BaselineSha256 = 'afc4e861a388a03e11378425880b009ed7ed0584ce12194a3df56a772ca0e4fe',
      [ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$CandidateSha256,
      [switch]$Windows10)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$os = Get-CimInstance Win32_OperatingSystem
$cpu = @(Get-CimInstance Win32_Processor)
if ($Windows10 -and ($os.ProductType -ne 1 -or [int]$os.BuildNumber -lt 10240 -or [int]$os.BuildNumber -ge 22000 -or
    !$cpu.Count -or @($cpu | Where-Object Architecture -ne 9).Count -or ![Environment]::Is64BitProcess)) {
    throw 'The Windows 10 check requires a native x64 Windows 10 desktop and 64-bit PowerShell 7.'
}
Get-Command 7z -ErrorAction Stop | Out-Null
$Baseline = (Resolve-Path -LiteralPath $Baseline).Path
$baselineHash = (Get-FileHash -LiteralPath $Baseline).Hash
if ($baselineHash -ne $BaselineSha256) { throw 'R10 baseline package digest mismatch' }
$versions = [ordered]@{ before = $Baseline }
if ($Candidate) {
    $Candidate = (Resolve-Path -LiteralPath $Candidate).Path
    $candidateHash = (Get-FileHash -LiteralPath $Candidate).Hash
    if ($CandidateSha256 -and $candidateHash -ne $CandidateSha256) { throw 'R10 candidate package digest mismatch' }
    if ($candidateHash -ne $baselineHash) { $versions.after = $Candidate }
}
$Evidence = [IO.Path]::GetFullPath($Evidence)
if (Test-Path -LiteralPath $Evidence) { throw 'Choose a fresh evidence directory.' }
New-Item -ItemType Directory -Force $Evidence | Out-Null
$fixture = (New-Item -ItemType Directory "$Evidence/fixtures").FullName
$os | Select-Object Caption,BuildNumber,OSArchitecture,TotalVisibleMemorySize,FreePhysicalMemory | ConvertTo-Json > "$Evidence/os.json"
$cpu | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors | ConvertTo-Json > "$Evidence/cpu.json"
Get-FileHash -LiteralPath @($versions.Values) | Select-Object Path,Hash | ConvertTo-Json > "$Evidence/packages.json"
# Keep the extracted controller/cache path under the .NET Framework path limit.
$work = Join-Path (Split-Path -Parent $Evidence) "m-$([guid]::NewGuid().ToString('N').Substring(0,8))"
$probeSource = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'OpeningProbe.cs')).Path
$keyboardSource = (Resolve-Path -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'NativeKeyboard.cs')).Path
foreach ($version in $versions.Keys) {
    $destination = Join-Path $work $version
    7z x $versions[$version] "-o$destination" -bso0 -bsp0
    $app = Join-Path $destination MoDocs
    & "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /platform:x64 "/r:$app/MoDocs.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll "/out:$app/MoDocs.GuiSmoke.exe" $probeSource $keyboardSource
}
function Invoke-Probe($version,$format,$mode,$memory) {
    $csv = "$Evidence/$version-$memory.csv"
    if (!(Test-Path $csv)) {
        'format,operation,sequence,open_ms,child_observed_ms,focus_observed_ms,input_sent_ms,first_edit_ms,lease_ms,integrity_ms,launch_ms,imports_ms,uno_ms,snapshot_ms,model_ms,peer_ms,load_ms,prepare_ms,activate_ms,input_attempts,shell_ready_ms,office_process_ms,uno_ready_ms,process_to_uno_ms' > $csv
    }
    $exe = Join-Path $work "$version/MoDocs/MoDocs.GuiSmoke.exe"
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    foreach ($argument in $format,$mode,$fixture,$csv,$memory) { $start.ArgumentList.Add($argument) }
    $trace = (New-Item -ItemType Directory "$Evidence/traces/$([guid]::NewGuid())" -Force).FullName
    $start.Environment['MODOCS_GUI_DIAGNOSTICS'] = $trace
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(90000)) { $process.Kill($true); throw "Opening probe timed out for $version $format $mode $memory" }
        if ($process.ExitCode) { throw "Opening probe failed for $version $format $mode $memory" }
    } finally {
        $process.Dispose()
        Remove-Item -LiteralPath $trace -Recurse
    }
}
$registryPath = 'HKCU:\Software\iegy\MoDocs\Workspace'
$settings = @{}
$item = Get-Item -LiteralPath $registryPath -ErrorAction SilentlyContinue
foreach ($name in 'Language','History','RememberWorkspace') {
    if ($item -and $item.GetValueNames() -contains $name) { $settings[$name] = $item.GetValue($name) }
}
try {
    if (!$item) { New-Item -Path $registryPath -Force | Out-Null }
    Set-ItemProperty -LiteralPath $registryPath -Name History -Value 'off'
    Set-ItemProperty -LiteralPath $registryPath -Name RememberWorkspace -Value 'off'
    foreach ($format in 'docx','xlsx','pptx') { Invoke-Probe before $format seed standard }
    Get-FileHash (Get-ChildItem $fixture -File).FullName | Select-Object Path,Hash | ConvertTo-Json > "$Evidence/fixtures.json"
    for ($sample = 0; $sample -lt $Samples; $sample++) {
        $order = if ($versions.Count -eq 2 -and $sample % 2) { @('after','before') } else { @($versions.Keys) }
        foreach ($format in 'docx','xlsx','pptx') {
            foreach ($memory in 'standard','low') {
                foreach ($mode in 'new','saved') {
                    foreach ($version in $order) { Invoke-Probe $version $format $mode $memory }
                }
            }
        }
    }
} finally {
    foreach ($name in 'Language','History','RememberWorkspace') {
        if ($settings.ContainsKey($name)) { Set-ItemProperty -LiteralPath $registryPath -Name $name -Value $settings[$name] }
        else { Remove-ItemProperty -LiteralPath $registryPath -Name $name -ErrorAction SilentlyContinue }
    }
    Remove-Item -LiteralPath $work -Recurse
}
