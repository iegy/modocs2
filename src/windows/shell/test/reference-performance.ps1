param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Evidence, [switch]$Constrained)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$App = (Resolve-Path -LiteralPath $App).Path
$fixtures = (Resolve-Path "$PSScriptRoot/../../../../tests/fixtures/windows-engine").Path
$os = Get-CimInstance Win32_OperatingSystem
if (!$Constrained -and ($os.ProductType -ne 1 -or $os.TotalVisibleMemorySize -gt 4194304)) {
    throw 'Native reference measurements require a Windows client with at most 4 GiB visible RAM.'
}
New-Item -ItemType Directory -Path $Evidence -ErrorAction Stop | Out-Null
$Evidence = (Resolve-Path $Evidence).Path
$mode = if ($Constrained) { 'constrained' } else { 'native' }
[ordered]@{mode=$mode; os=$os.Caption; build=$os.BuildNumber; visibleKiB=$os.TotalVisibleMemorySize; availableKiB=$os.FreePhysicalMemory;
    applicationJobLimitMiB=$(if ($Constrained) {900} else {$null}); cpu=@(Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors);
    exeSHA256=(Get-FileHash "$App/MoDocs.exe").Hash} | ConvertTo-Json -Depth 4 > "$Evidence/host.json"
$runner = Join-Path $App MoDocs.GuiSmoke.exe
if (Test-Path -LiteralPath $runner) { throw 'Reference harness destination is occupied' }
try {
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 /main:ReferencePerformance "/r:$App\MoDocs.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$runner" "$PSScriptRoot\Performance.cs" "$PSScriptRoot\ReferencePerformance.cs"
    $csv = Join-Path $Evidence samples.csv
    'scenario,elapsed_ms,tree_private_bytes,tree_cpu_ms,process_count' > $csv
    'scenario,pid,parent_pid,image,private_bytes,cpu_ms' > "$Evidence/process-samples.csv"
    'scenario,lease_ms,integrity_ms,launch_ms,imports_ms,uno_connect_ms,snapshot_ms,model_ms,peer_ms,load_ms,prepare_ms,activate_ms' > "$Evidence/open-stages.csv"
    foreach ($sample in 1..10) {
        $proc = Start-Process $runner -ArgumentList "`"$csv`" `"$fixtures`" $mode $sample" -PassThru -NoNewWindow
        try {
            if (!$proc.WaitForExit(150000)) { $proc.Kill($true); throw "Reference sample $sample timed out" }
            if ($proc.ExitCode) { throw "Reference sample $sample failed ($($proc.ExitCode))" }
        } finally { $proc.Dispose() }
    }
} finally { Remove-Item -LiteralPath $runner -ErrorAction SilentlyContinue }
