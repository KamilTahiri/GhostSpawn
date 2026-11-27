# Verifies that a screenshot is a real PNG (signature + decodes) and is not a blank (solid black or one-color) image.
# Exit code 0 = OK.
param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

if (-not (Test-Path $Path)) { "FAIL file not found: $Path"; exit 1 }
$bytes = [IO.File]::ReadAllBytes((Resolve-Path $Path))
$sig = [byte[]](0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
if ($bytes.Length -lt 8 -or (Compare-Object $sig $bytes[0..7])) { "FAIL not a PNG signature"; exit 1 }

$bmp = [Drawing.Bitmap]::new((Resolve-Path $Path).Path)   # throws if it does not decode
try {
    $n = 0; $sum = 0.0; $sumSq = 0.0; $nonBlack = 0
    $colors = [Collections.Generic.HashSet[int]]::new()
    $stepX = [Math]::Max(1, [int]($bmp.Width / 200)); $stepY = [Math]::Max(1, [int]($bmp.Height / 200))
    for ($y = 0; $y -lt $bmp.Height; $y += $stepY) {
        for ($x = 0; $x -lt $bmp.Width; $x += $stepX) {
            $c = $bmp.GetPixel($x, $y)
            $lum = 0.299 * $c.R + 0.587 * $c.G + 0.114 * $c.B
            $n++; $sum += $lum; $sumSq += $lum * $lum
            if ($c.R + $c.G + $c.B -gt 0) { $nonBlack++ }
            [void]$colors.Add($c.ToArgb())
        }
    }
    $mean = $sum / $n; $variance = $sumSq / $n - $mean * $mean
    "PNG {0}x{1}, {2} sampled px, mean luminance {3:N1}, variance {4:N1}, non-black {5:P1}, distinct colors {6}" -f `
        $bmp.Width, $bmp.Height, $n, $mean, $variance, ($nonBlack / $n), $colors.Count
    if ($nonBlack -eq 0) { "FAIL image is solid black"; exit 1 }
    if ($colors.Count -lt 3 -or $variance -lt 1) { "FAIL image is (nearly) a single color"; exit 1 }
    "PASS screenshot has real content"
    exit 0
}
finally { $bmp.Dispose() }
