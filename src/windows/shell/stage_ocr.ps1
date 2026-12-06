param([Parameter(Mandatory)][string]$App, [Parameter(Mandatory)][string]$Work)
# R14 Mo Scan: the local OCR engine. Tesseract (Apache-2.0) from the UB Mannheim
# Windows build and the Arabic and English LSTM models from tessdata_best
# (Apache-2.0), all pinned by SHA-256. Only the command-line engine and the
# libraries it loads are shipped; training tools and other languages are not.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$ocr = Join-Path $App 'runtime/ocr'
$pins = @(
    @{Name='tesseract-ocr-w64-setup-5.4.0.20240606.exe'; Url='https://github.com/UB-Mannheim/tesseract/releases/download/v5.4.0.20240606/tesseract-ocr-w64-setup-5.4.0.20240606.exe'; Hash='C885FFF6998E0608BA4BB8AB51436E1C6775C2BAFC2559A19B423E18678B60C9'},
    @{Name='ara.traineddata'; Url='https://github.com/tesseract-ocr/tessdata_best/raw/4.1.0/ara.traineddata'; Hash='AB9D157D8E38CA00E7E39C7D5363A5239E053F5B0DBDB3167DDE9D8124335896'},
    @{Name='eng.traineddata'; Url='https://github.com/tesseract-ocr/tessdata_best/raw/4.1.0/eng.traineddata'; Hash='8280AED0782FE27257A68EA10FE7EF324CA0F8D85BD2FD145D1C2B560BCB66BA'}
)
$unpinned = @()
foreach ($pin in $pins) {
    $file = Join-Path $Work $pin.Name
    curl.exe --fail --location --silent --show-error --max-time 300 --output $file $pin.Url
    $digest = (Get-FileHash -LiteralPath $file).Hash
    Write-Host "OCR input $($pin.Name) SHA-256 $digest ($((Get-Item $file).Length) bytes)"
    if (!$pin.Hash) { $unpinned += $pin.Name } elseif ($digest -ne $pin.Hash) { throw "Unexpected $($pin.Name) digest" }
}
if ($unpinned.Count) { throw "OCR inputs are not pinned yet: $($unpinned -join ', '). Record the digests printed above." }

$layout = Join-Path $Work 'tesseract-layout'
7z x (Join-Path $Work $pins[0].Name) "-o$layout" -bso0 -bsp0
$engine = @(Get-ChildItem $layout -Filter tesseract.exe -Recurse -File)
if ($engine.Count -ne 1) { throw 'Unexpected Tesseract installer layout' }
$root = $engine[0].Directory.FullName
New-Item -ItemType Directory -Path "$ocr/tessdata", "$ocr/licenses" -Force | Out-Null
# The installer also carries the training tools and their libraries (cairo,
# pango, glib, ICU...). Ship only what tesseract.exe loads: follow the import
# and delay-import tables of each PE file from the engine down.
function Get-PeImports([string]$Path) {
    $b = [IO.File]::ReadAllBytes($Path)
    $pe = [BitConverter]::ToInt32($b, 0x3C)
    $sections = [BitConverter]::ToUInt16($b, $pe + 6)
    $optional = $pe + 24
    $magic = [BitConverter]::ToUInt16($b, $optional)
    $dirs = $optional + $(if ($magic -eq 0x20b) { 112 } else { 96 })
    $table = $optional + [BitConverter]::ToUInt16($b, $pe + 20)
    $offset = {
        param([uint32]$rva)
        for ($i = 0; $i -lt $sections; $i++) {
            $s = $table + 40 * $i
            $va = [BitConverter]::ToUInt32($b, $s + 12); $size = [Math]::Max([BitConverter]::ToUInt32($b, $s + 8), [BitConverter]::ToUInt32($b, $s + 16))
            if ($rva -ge $va -and $rva -lt $va + $size) { return [int]($rva - $va + [BitConverter]::ToUInt32($b, $s + 20)) }
        }
        return -1
    }
    $name = {
        param([uint32]$rva)
        $at = & $offset $rva; if ($at -lt 0) { return $null }
        $end = $at; while ($b[$end] -ne 0) { $end++ }
        [Text.Encoding]::ASCII.GetString($b, $at, $end - $at)
    }
    $found = @()
    foreach ($entry in @(@{Dir = 1; Size = 20; Field = 12}, @{Dir = 13; Size = 32; Field = 4})) {
        $rva = [BitConverter]::ToUInt32($b, $dirs + 8 * $entry.Dir)
        if (!$rva) { continue }
        $at = & $offset $rva
        while ($at -ge 0) {
            $nameRva = [BitConverter]::ToUInt32($b, $at + $entry.Field)
            if (!$nameRva) { break }
            $found += & $name $nameRva
            $at += $entry.Size
        }
    }
    $found
}
$available = @{}
Get-ChildItem $root -Filter '*.dll' -File | ForEach-Object { $available[$_.Name.ToLowerInvariant()] = $_.FullName }
$needed = [Collections.Generic.HashSet[string]]::new()
$queue = [Collections.Generic.Queue[string]]::new()
$queue.Enqueue($engine[0].FullName)
while ($queue.Count) {
    foreach ($import in Get-PeImports $queue.Dequeue()) {
        $key = $import.ToLowerInvariant()
        if ($available.ContainsKey($key) -and $needed.Add($key)) { $queue.Enqueue($available[$key]) }
    }
}
if (!($needed | Where-Object { $_ -like 'libtesseract*' })) { throw 'Tesseract library not found among the imports' }
Copy-Item -LiteralPath $engine[0].FullName -Destination $ocr
foreach ($key in $needed) { Copy-Item -LiteralPath $available[$key] -Destination $ocr }
foreach ($model in 'ara', 'eng') { Copy-Item -LiteralPath (Join-Path $Work "$model.traineddata") -Destination "$ocr/tessdata" }
Get-ChildItem $layout -Recurse -File | Where-Object { $_.Name -match '^(LICENSE|COPYING|AUTHORS)' -or $_.Directory.Name -match '^(doc|licenses?)$' } |
    ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path "$ocr/licenses" ($_.Directory.Name + '-' + $_.Name)) -Force }

if (!(Get-ChildItem "$ocr/licenses" -File)) { throw 'The Tesseract build shipped no license texts' }
Write-Host ("OCR libraries: " + ((Get-ChildItem $ocr -Filter '*.dll' -File).Name -join ', '))
Write-Host ("OCR license texts: " + ((Get-ChildItem "$ocr/licenses" -File).Name -join ', '))

# Fail the build, not the user's first scan: the engine must start on a clean
# machine with only the shipped files and read both bundled languages.
$version = & "$ocr/tesseract.exe" --version 2>&1 | Out-String
if ($version -notmatch 'tesseract v?5\.') { throw "Tesseract did not start: $version" }
$langs = & "$ocr/tesseract.exe" --list-langs --tessdata-dir "$ocr/tessdata" 2>&1 | Out-String
if ($langs -notmatch '(?m)^ara\s*$' -or $langs -notmatch '(?m)^eng\s*$') { throw "Bundled OCR languages missing: $langs" }
$size = (Get-ChildItem $ocr -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ("OCR engine staged: {0} files, {1:N1} MB. {2}" -f (Get-ChildItem $ocr -Recurse -File).Count, ($size / 1MB), ($version -split "`n")[0].Trim())
