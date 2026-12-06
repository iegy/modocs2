# Shared by the native build steps (stage_ocr.ps1, stage_archive.ps1).
$ErrorActionPreference = 'Stop'

# One pinned vcpkg checkout per build folder, bootstrapped once.
function Initialize-Vcpkg([string]$Work, [string]$Commit) {
    $vcpkg = Join-Path $Work 'vcpkg'
    if (Test-Path (Join-Path $vcpkg 'vcpkg.exe')) {
        if ((git -C $vcpkg rev-parse HEAD) -ne $Commit) { throw "The vcpkg checkout in $vcpkg is not $Commit" }
        return $vcpkg
    }
    $null = git init --quiet $vcpkg
    $null = git -C $vcpkg fetch --quiet --depth 1 https://github.com/microsoft/vcpkg $Commit
    $null = git -C $vcpkg checkout --quiet FETCH_HEAD
    & "$vcpkg/bootstrap-vcpkg.bat" -disableMetrics | Out-Null
    return $vcpkg
}

# The DLL names a PE file imports, also delay-loaded ones.
function Get-PeImports([string]$Path) {
    $b = [IO.File]::ReadAllBytes($Path)
    $pe = [BitConverter]::ToInt32($b, 0x3C)
    $sections = [BitConverter]::ToUInt16($b, $pe + 6)
    $optional = $pe + 24
    $dirs = $optional + $(if ([BitConverter]::ToUInt16($b, $optional) -eq 0x20b) { 112 } else { 96 })
    $table = $optional + [BitConverter]::ToUInt16($b, $pe + 20)
    $offset = {
        param([uint32]$rva)
        for ($i = 0; $i -lt $sections; $i++) {
            $s = $table + 40 * $i
            $va = [BitConverter]::ToUInt32($b, $s + 12)
            $size = [Math]::Max([BitConverter]::ToUInt32($b, $s + 8), [BitConverter]::ToUInt32($b, $s + 16))
            if ($rva -ge $va -and $rva -lt $va + $size) { return [int]($rva - $va + [BitConverter]::ToUInt32($b, $s + 20)) }
        }
        return -1
    }
    foreach ($entry in @(@{Dir = 1; Size = 20; Field = 12}, @{Dir = 13; Size = 32; Field = 4})) {
        $rva = [BitConverter]::ToUInt32($b, $dirs + 8 * $entry.Dir)
        if (!$rva) { continue }
        $at = & $offset $rva
        while ($at -ge 0) {
            $nameRva = [BitConverter]::ToUInt32($b, $at + $entry.Field)
            if (!$nameRva) { break }
            $start = & $offset $nameRva
            $end = $start; while ($b[$end] -ne 0) { $end++ }
            [Text.Encoding]::ASCII.GetString($b, $start, $end - $start)
            $at += $entry.Size
        }
    }
}

# A shipped binary may import Windows system libraries only: no Visual C++
# runtime (a build machine has it in System32, a user's PC may not) and
# nothing that vcpkg built as a DLL.
function Assert-WindowsImports([string]$Path, [string]$Installed) {
    $imports = @(Get-PeImports $Path)
    $foreign = @($imports | Where-Object { $_ -match '^(vcruntime|msvcp|vcomp|concrt|api-ms-win-crt|ucrtbase)' -or
        !(Test-Path (Join-Path "$env:WINDIR\System32" $_)) -or (Test-Path (Join-Path $Installed "bin/$_")) })
    if ($foreign.Count) { throw "$([IO.Path]::GetFileName($Path)) needs libraries MoDocs does not ship: $($foreign -join ', ')" }
    return $imports
}
