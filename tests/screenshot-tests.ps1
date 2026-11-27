# Screenshot regression tests for ghostrun --screenshot. Exit code = number of failed checks.
#  1. Colour accuracy: Edge (temp profile, InPrivate) shows a #FFFFFF page with a #FF0000 square;
#     the PNG must contain both colours exactly (no dimming, no alpha darkening).
#  2. Popups: a #0000FF WinForms window with an owned MessageBox; the dialog must be composited on top.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostRun\bin\Release\net10.0\win-x64\ghostrun.exe",
    [switch]$KeepImages
)
# Not 'Stop': in Windows PowerShell 5.1, 2>&1 on a native exe turns every stderr line (Edge logs some)
# into a terminating error.
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Drawing
$Exe = (Resolve-Path $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "ghostrun-shot-tests-$PID"
New-Item -ItemType Directory -Force $work | Out-Null
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }

# --- 1. colour accuracy -------------------------------------------------------------------------
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { "SKIP colour test: msedge.exe not found" }
else {
    $png = Join-Path $work 'color.png'
    $url = "data:text/html,<body style='margin:0;background:%23FFFFFF'><div style='width:300px;height:300px;margin:80px;background:%23FF0000'></div></body>"
    # --inprivate: a fresh profile still signs in with the Windows account and shows a modal "sync" dialog
    # whose scrim dims the page. InPrivate never signs in.
    & $Exe --timeout 10 --wait-all --screenshot $png -- $edge "--user-data-dir=$work\edge" --inprivate --no-first-run --no-default-browser-check $url 2>&1 | Out-Null
    Check (Test-Path $png) 'colour: PNG written'
    if (Test-Path $png) {
        & "$PSScriptRoot\check-colors.ps1" -Path $png -Colors 'FFFFFF', 'FF0000' | ForEach-Object { "  $_" }
        Check ($LASTEXITCODE -eq 0) 'colour: exact #FFFFFF and #FF0000 pixels present'
    }
}

# --- 2. popup on top of its parent ----------------------------------------------------------------
$png = Join-Path $work 'popup.png'
$log = & $Exe --verbose --timeout 6 --screenshot $png -- powershell -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot\fixtures\popup.ps1" 2>&1 | ForEach-Object { "$_" }
$kept = @($log | Where-Object { $_ -match '^\[ghostrun\] screenshot: keep ' })
$iDialog = [array]::IndexOf($kept, ($kept | Where-Object { $_ -match 'class="#32770"' } | Select-Object -First 1))
$iParent = [array]::IndexOf($kept, ($kept | Where-Object { $_ -match 'title="GhostRun parent"' } | Select-Object -First 1))
Check ($iDialog -ge 0 -and $iParent -ge 0 -and $iDialog -lt $iParent) 'popup: dialog captured and above its parent in Z-order'
if (Test-Path $png) {
    & "$PSScriptRoot\check-colors.ps1" -Path $png -Colors '0000FF' | ForEach-Object { "  $_" }
    Check ($LASTEXITCODE -eq 0) 'popup: blue parent window visible'
    $bmp = [Drawing.Bitmap]::new($png)
    try {
        # The MessageBox is centred over the parent, which is the whole canvas: the centre must not be blue.
        $c = $bmp.GetPixel([int]($bmp.Width / 2), [int]($bmp.Height / 2))
        Check (-not ($c.R -eq 0 -and $c.G -eq 0 -and $c.B -eq 255)) "popup: dialog drawn over the parent (centre pixel $($c.R),$($c.G),$($c.B))"
        # No black bands from DPI scaling: the right and bottom edge of the parent's client area are blue.
        $r = $bmp.GetPixel($bmp.Width - 3, [int]($bmp.Height * 0.8)); $b = $bmp.GetPixel([int]($bmp.Width * 0.2), $bmp.Height - 3)
        Check ($r.B -eq 255 -and $b.B -eq 255) 'popup: parent fills the canvas (no DPI black bands)'
    }
    finally { $bmp.Dispose() }
}

if ($KeepImages) { "images kept in $work" } else { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
exit $failed
