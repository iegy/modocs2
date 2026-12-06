param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Work, [string]$Cache)
# R15 Mo Archive: libarchive (BSD-2-Clause) built from source with the same
# pinned vcpkg as the OCR engine, as one archive.dll with zlib, bzip2 and
# liblzma linked in statically and the C runtime static too, so it imports
# Windows system libraries only. ZIP AES encryption uses Windows CNG (bcrypt);
# OpenSSL, libxml2 and the other optional codecs are left out. The Python side
# talks to it through libarchive-c (CC0), bundled as a pinned wheel.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/native_tools.ps1"
$vcpkgCommit = '9eec002df1cd109f8f104cd966a763daf9751489'  # vcpkg 2026.10.16, as stage_ocr.ps1
$triplet = 'x64-windows-modocs-archive'
$ports = 'libarchive[core,bzip2,lzma]', 'bzip2[core]', 'liblzma[core]', 'zlib'
$shipped = 'bzip2', 'libarchive', 'liblzma', 'zlib'

$vcpkg = Initialize-Vcpkg $Work $vcpkgCommit
if ($Cache) {
    New-Item -ItemType Directory -Path $Cache -Force | Out-Null
    $env:VCPKG_BINARY_SOURCES = "clear;files,$Cache,readwrite"
}
# Static libraries and static CRT everywhere, except libarchive itself, which
# Python loads as a DLL.
$triplets = Join-Path $Work 'vcpkg-triplets'
New-Item -ItemType Directory -Path $triplets -Force | Out-Null
@'
set(VCPKG_TARGET_ARCHITECTURE x64)
set(VCPKG_CRT_LINKAGE static)
set(VCPKG_LIBRARY_LINKAGE static)
set(VCPKG_BUILD_TYPE release)
if(PORT STREQUAL "libarchive")
    set(VCPKG_LIBRARY_LINKAGE dynamic)
endif()
'@ | Set-Content -Encoding utf8NoBOM (Join-Path $triplets "$triplet.cmake")
$clock = [Diagnostics.Stopwatch]::StartNew()
& "$vcpkg/vcpkg.exe" install @ports --triplet $triplet "--overlay-triplets=$triplets" --clean-after-build --no-print-usage
Write-Host ("Archive library built or restored in {0:N0} s" -f $clock.Elapsed.TotalSeconds)
$installed = Join-Path $vcpkg "installed/$triplet"
$present = @(Get-ChildItem "$installed/share" -Directory | Where-Object { Test-Path "$($_.FullName)/vcpkg.spdx.json" } |
    ForEach-Object Name | Where-Object { $_ -notlike 'vcpkg-*' } | Sort-Object)
if (Compare-Object $present $shipped) { throw "Unexpected libraries in the archive build: $($present -join ', ')" }
$dlls = @(Get-ChildItem "$installed/bin" -Filter '*.dll')
if ($dlls.Count -ne 1 -or $dlls[0].Name -ne 'archive.dll') { throw "Expected archive.dll alone: $($dlls.Name -join ', ')" }
$imports = Assert-WindowsImports $dlls[0].FullName $installed
Write-Host ("Archive library imports only Windows: " + ($imports -join ', '))

$target = Join-Path $App 'runtime/archive'
New-Item -ItemType Directory -Path "$target/licenses" -Force | Out-Null
Copy-Item -LiteralPath $dlls[0].FullName -Destination $target
foreach ($port in $shipped) {
    $copyright = Join-Path $installed "share/$port/copyright"
    if (!(Test-Path $copyright)) { throw "Missing license text for $port" }
    Copy-Item -LiteralPath $copyright -Destination "$target/licenses/$port.txt"
}
$versions = foreach ($port in $shipped) {
    $spdx = Get-Content -Raw (Join-Path $installed "share/$port/vcpkg.spdx.json") | ConvertFrom-Json
    "$port $(($spdx.packages | Where-Object name -eq $port | Select-Object -First 1).versionInfo)"
}
Write-Host ("Archive libraries: " + ($versions -join ', '))
Write-Host ("Archive library staged: {0:N1} MB" -f ((Get-Item "$target/archive.dll").Length / 1MB))
