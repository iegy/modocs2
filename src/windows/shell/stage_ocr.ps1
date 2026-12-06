param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Work, [string]$Cache)
# R14 Mo Scan: the local OCR engine. Tesseract (Apache-2.0) is built from source
# with vcpkg at a pinned release, statically linked against permissively
# licensed libraries only (Leptonica, libjpeg-turbo, libspng, libpng, libtiff,
# zlib), so MoDocs ships one tesseract.exe with no extra DLLs and every license
# text comes from the build itself. The Arabic and English LSTM models come from
# tessdata_best (Apache-2.0), pinned by SHA-256.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$ocr = Join-Path $App 'runtime/ocr'
$vcpkgCommit = '9eec002df1cd109f8f104cd966a763daf9751489'  # vcpkg 2026.10.16
$triplet = 'x64-windows-static-release'
# No curl or libarchive in Tesseract and no GIF, WebP or JPEG 2000 in Leptonica:
# MoDocs passes PNG, JPEG, TIFF and BMP files and rendered pages only, and the
# engine never touches the network. The stock ports require those libraries, so
# two overlay ports switch them off with the projects' own build options.
$ports = 'tesseract[core]', 'leptonica[core]', 'tiff[core,jpeg,zip]', 'libjpeg-turbo[core]', 'libpng[core]', 'zlib'
# libjpeg-turbo 3.2 reads PNG through libspng (BSD-2-Clause).
$shipped = 'leptonica', 'libjpeg-turbo', 'libpng', 'libspng', 'tesseract', 'tiff', 'zlib'
$models = @(
    @{Name='ara.traineddata'; Url='https://github.com/tesseract-ocr/tessdata_best/raw/4.1.0/ara.traineddata'; Hash='AB9D157D8E38CA00E7E39C7D5363A5239E053F5B0DBDB3167DDE9D8124335896'},
    @{Name='eng.traineddata'; Url='https://github.com/tesseract-ocr/tessdata_best/raw/4.1.0/eng.traineddata'; Hash='8280AED0782FE27257A68EA10FE7EF324CA0F8D85BD2FD145D1C2B560BCB66BA'},
    # The glyphless font Tesseract's own PDF output needs, from its 5.5.3 source.
    @{Name='pdf.ttf'; Url='https://github.com/tesseract-ocr/tesseract/raw/5.5.3/tessdata/pdf.ttf'; Hash='C7845420925A23D88ED830A63957B8AF85A66A8DAF8D9FC90E843673B2EF1A59'}
)
foreach ($model in $models) {
    $file = Join-Path $Work $model.Name
    curl.exe --fail --location --silent --show-error --max-time 300 --output $file $model.Url
    if ((Get-FileHash -LiteralPath $file).Hash -ne $model.Hash) { throw "Unexpected $($model.Name) digest" }
}

$vcpkg = Join-Path $Work 'vcpkg'
git init --quiet $vcpkg
git -C $vcpkg fetch --quiet --depth 1 https://github.com/microsoft/vcpkg $vcpkgCommit
git -C $vcpkg checkout --quiet FETCH_HEAD
& "$vcpkg/bootstrap-vcpkg.bat" -disableMetrics | Out-Null

$overlay = Join-Path $Work 'vcpkg-overlay'
function Set-OverlayPort([string]$Name, [string[]]$Drop, [string[][]]$Edits) {
    $port = Join-Path $overlay $Name
    Copy-Item -Recurse (Join-Path $vcpkg "ports/$Name") $port
    $manifest = Get-Content -Raw (Join-Path $port 'vcpkg.json') | ConvertFrom-Json
    $names = @($manifest.dependencies | ForEach-Object { if ($_ -is [string]) { $_ } else { $_.name } })
    foreach ($d in $Drop) { if ($d -notin $names) { throw "The $Name port no longer depends on $d" } }
    $manifest.dependencies = @($manifest.dependencies | Where-Object { ($(if ($_ -is [string]) { $_ } else { $_.name })) -notin $Drop })
    $manifest | ConvertTo-Json -Depth 20 | Set-Content -Encoding utf8NoBOM (Join-Path $port 'vcpkg.json')
    $portfile = Join-Path $port 'portfile.cmake'
    $text = (Get-Content -Raw $portfile) -replace "`r`n", "`n"
    foreach ($edit in $Edits) {
        if (!$text.Contains($edit[0])) { throw "The $Name port changed: missing '$($edit[0])'" }
        $text = $text.Replace($edit[0], $edit[1])
    }
    Set-Content -NoNewline -Encoding utf8NoBOM $portfile $text
}
Set-OverlayPort tesseract 'curl', 'libarchive' @(
    , @('-DCMAKE_REQUIRE_FIND_PACKAGE_LibArchive=ON', '-DDISABLE_ARCHIVE=ON')
    , @('-DCMAKE_REQUIRE_FIND_PACKAGE_CURL=ON', '-DDISABLE_CURL=ON')
    , @("find_dependency(CURL)`n", '')
    , @("find_dependency(LibArchive)`n", ''))
Set-OverlayPort leptonica 'giflib', 'libwebp', 'openjpeg' @(
    , @('-DCMAKE_REQUIRE_FIND_PACKAGE_GIF=TRUE', "-DENABLE_GIF=OFF`n        -DENABLE_WEBP=OFF`n        -DENABLE_OPENJPEG=OFF"))
if ($Cache) {
    New-Item -ItemType Directory -Path $Cache -Force | Out-Null
    $env:VCPKG_BINARY_SOURCES = "clear;files,$Cache,readwrite"
}
$clock = [Diagnostics.Stopwatch]::StartNew()
& "$vcpkg/vcpkg.exe" install @ports --triplet $triplet "--overlay-ports=$overlay" --clean-after-build --no-print-usage
Write-Host ("OCR engine built or restored in {0:N0} s" -f $clock.Elapsed.TotalSeconds)
$installed = Join-Path $vcpkg "installed/$triplet"
$present = @(Get-ChildItem "$installed/share" -Directory | Where-Object { Test-Path "$($_.FullName)/vcpkg.spdx.json" } |
    ForEach-Object Name | Where-Object { $_ -notlike 'vcpkg-*' } | Sort-Object)
if (Compare-Object $present $shipped) { throw "Unexpected libraries in the OCR build: $($present -join ', ')" }

# The engine must be self-contained: it may import Windows system libraries only.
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
$engine = Join-Path $installed 'tools/tesseract/tesseract.exe'
$imports = @(Get-PeImports $engine)
# A build machine has the Visual C++ runtime in System32; a user's PC may not.
$foreign = @($imports | Where-Object { $_ -match '^(vcruntime|msvcp|vcomp|concrt|api-ms-win-crt)' -or
    !(Test-Path (Join-Path "$env:WINDIR\System32" $_)) -or (Test-Path (Join-Path $installed "bin/$_")) })
if ($foreign.Count) { throw "tesseract.exe needs libraries MoDocs does not ship: $($foreign -join ', ')" }
Write-Host ("OCR engine imports only Windows: " + ($imports -join ', '))

New-Item -ItemType Directory -Path "$ocr/tessdata", "$ocr/licenses" -Force | Out-Null
Copy-Item -LiteralPath $engine -Destination $ocr
foreach ($model in $models) { Copy-Item -LiteralPath (Join-Path $Work $model.Name) -Destination "$ocr/tessdata" }
foreach ($port in $shipped) {
    $copyright = Join-Path $installed "share/$port/copyright"
    if (!(Test-Path $copyright)) { throw "Missing license text for $port" }
    Copy-Item -LiteralPath $copyright -Destination "$ocr/licenses/$port.txt"
}
Copy-Item -LiteralPath "$PSScriptRoot/licenses/tessdata_best-LICENSE.txt" -Destination "$ocr/licenses/tessdata_best.txt"
$versions = foreach ($port in $shipped) {
    $spdx = Get-Content -Raw (Join-Path $installed "share/$port/vcpkg.spdx.json") | ConvertFrom-Json
    "$port $(($spdx.packages | Where-Object name -eq $port | Select-Object -First 1).versionInfo)"
}
Write-Host ("OCR libraries: " + ($versions -join ', '))

# Fail the build, not the user's first scan: the engine must start on a clean
# machine with only the shipped files and read both bundled languages.
$version = & "$ocr/tesseract.exe" --version 2>&1 | Out-String
if ($version -notmatch 'tesseract v?5\.') { throw "Tesseract did not start: $version" }
if ($version -match '(?i)libcurl|libarchive|giflib|libwebp|libopenjp') { throw "The OCR engine links a library MoDocs leaves out: $version" }
$langs = & "$ocr/tesseract.exe" --list-langs --tessdata-dir "$ocr/tessdata" 2>&1 | Out-String
if ($langs -notmatch '(?m)^ara\s*$' -or $langs -notmatch '(?m)^eng\s*$') { throw "Bundled OCR languages missing: $langs" }
$size = (Get-ChildItem $ocr -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ("OCR engine staged: {0} files, {1:N1} MB. {2}" -f (Get-ChildItem $ocr -Recurse -File).Count, ($size / 1MB), ($version -split "`n")[0].Trim())
