# Counts exact-color pixels in a PNG. Fails unless every requested color occurs at least -MinPixels times.
# Example: check-colors.ps1 shot.png -Colors 'FFFFFF','FF0000'
param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][string[]]$Colors,
    [int]$MinPixels = 1000
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$bmp = [Drawing.Bitmap]::new((Resolve-Path $Path).Path)
try {
    $rect = [Drawing.Rectangle]::new(0, 0, $bmp.Width, $bmp.Height)
    $data = $bmp.LockBits($rect, 'ReadOnly', [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $bytes = [byte[]]::new($data.Stride * $bmp.Height)
    [Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
    $bmp.UnlockBits($data)

    $want = @{}
    foreach ($c in $Colors) { $v = [Convert]::ToInt32($c.TrimStart('#'), 16); $want[$v] = 0 }
    for ($i = 0; $i -lt $bytes.Length; $i += 4) {
        # [int] casts matter: in PowerShell a [byte] shifted left stays a byte and overflows to 0.
        $rgb = ([int]$bytes[$i + 2] -shl 16) -bor ([int]$bytes[$i + 1] -shl 8) -bor [int]$bytes[$i]
        if ($want.ContainsKey($rgb)) { $want[$rgb]++ }
    }
    $failed = 0
    foreach ($k in $want.Keys) {
        $ok = $want[$k] -ge $MinPixels; if (-not $ok) { $failed++ }
        "{0} #{1:X6} (rgb {2},{3},{4}): {5} exact pixels" -f ($(if ($ok) { 'PASS' } else { 'FAIL' })), $k, ($k -shr 16), (($k -shr 8) -band 255), ($k -band 255), $want[$k]
    }
    "image {0}x{1}" -f $bmp.Width, $bmp.Height
    exit $failed
}
finally { $bmp.Dispose() }
