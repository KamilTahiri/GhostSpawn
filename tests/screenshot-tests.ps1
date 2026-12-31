# Screenshot regression tests for ghostspawn --screenshot. Exit code = number of failed checks.
#  1. Colour accuracy: Edge (temp profile, InPrivate) shows a #FFFFFF page with a #FF0000 square;
#     the PNG must contain both colours exactly (no dimming, no alpha darkening).
#  2. Popups: a #0000FF WinForms window with an owned MessageBox; the dialog must be composited on top.
#  3. Wide WPF window (5 columns, edge markers): nothing cropped or blank, WPF render switch restored.
#  4. Hard-killed --screenshot and --software-render runs: watchdog and next-run WPF repair.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe",
    [switch]$KeepImages
)
# Not 'Stop': in Windows PowerShell 5.1, 2>&1 on a native exe turns every stderr line (Edge logs some)
# into a terminating error.
$ErrorActionPreference = 'Continue'
$env:GHOSTSPAWN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)
Add-Type -AssemblyName System.Drawing
$Exe = (Resolve-Path $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-shot-tests-$PID"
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
$kept = @($log | Where-Object { $_ -match '^\[ghostspawn\] screenshot: keep ' })
$iDialog = [array]::IndexOf($kept, ($kept | Where-Object { $_ -match 'class="#32770"' } | Select-Object -First 1))
$iParent = [array]::IndexOf($kept, ($kept | Where-Object { $_ -match 'title="GhostSpawn parent"' } | Select-Object -First 1))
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

# --- 3. wide WPF window: every column and both edge markers -------------------------------------
# Hardware-rendered WPF never reaches a hidden desktop (blank or partial capture, e.g. 2.5 of 5 gallery columns);
# ghostspawn switches WPF to software rendering for --screenshot runs and must put the per-user switch back.
$wpfKey = 'HKCU:\Software\Microsoft\Avalon.Graphics'
function WpfSwitch { (Get-ItemProperty $wpfKey -ErrorAction SilentlyContinue).DisableHWAcceleration }
$wpfJournal = Join-Path $env:USERPROFILE '.ghostspawn\wpf-render.json'
$wpfBefore = WpfSwitch
$wide = "$PSScriptRoot\fixtures\wide-wpf.ps1"
$png = Join-Path $work 'wide.png'
$log = & $Exe --verbose --timeout 6 --screenshot $png -- powershell -NoProfile -ExecutionPolicy Bypass -File $wide 2>&1 | ForEach-Object { "$_" }
$log | Where-Object { $_ -match 'wpf:|composited' } | ForEach-Object { "  $_" }
if (Test-Path $png) {
    & "$PSScriptRoot\check-colors.ps1" -Path $png -Colors '00FF00', 'FF0000', '0000FF', 'FFFF00', '00FFFF', 'FF8000', 'FF00FF' | ForEach-Object { "  $_" }
    Check ($LASTEXITCODE -eq 0) 'wide: left marker, all 5 columns and right marker present with exact colours'
    $bmp = [Drawing.Bitmap]::new($png)
    try {
        $y = [int]($bmp.Height / 2)
        $l = $bmp.GetPixel(15, $y); $r = $bmp.GetPixel($bmp.Width - 15, $y)
        Check ($l.R -eq 0 -and $l.G -eq 255 -and $l.B -eq 0) "wide: far-left marker at the left edge of the image ($($l.R),$($l.G),$($l.B))"
        Check ($r.R -eq 255 -and $r.G -eq 0 -and $r.B -eq 255) "wide: far-right marker at the right edge of the image ($($r.R),$($r.G),$($r.B)), width $($bmp.Width)"
    }
    finally { $bmp.Dispose() }
}
else { Check $false 'wide: PNG written' }
Check ((WpfSwitch) -eq $wpfBefore -and -not (Test-Path $wpfJournal)) "wide: WPF render switch restored ('$(WpfSwitch)', was '$wpfBefore') and no journal left"

# --- 4. ghostspawn hard-killed during a --screenshot run ----------------------------------------------
if ($wpfBefore -eq 1) { 'SKIP wpf repair: DisableHWAcceleration is already 1 for this user (ghostspawn leaves it alone)' }
else {
    # 4a. The same watchdog protects both the implicit and explicit WPF switch.
    foreach ($option in @("-s `"$work\killed-wd.png`"", '--software-render')) {
        $arguments = @('-v', '-t', '30', $option, '--', 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$wide`"")
        $g = Start-Process $Exe -ArgumentList $arguments -NoNewWindow -PassThru -RedirectStandardError "$work\kw.err" -RedirectStandardOutput "$work\kw.out"
        $ready = 'watchdog pid \d+ started for WPF render switch .*, ready$'
        for ($i = 0; $i -lt 50 -and -not (Select-String -Path "$work\kw.err" -Pattern $ready -Quiet -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
        Check ($i -lt 50 -and (WpfSwitch) -eq 1 -and (Test-Path $wpfJournal)) "wpf watchdog: switch set and watchdog ready ($option)"
        Stop-Process -Id $g.Id -Force; Start-Sleep -Milliseconds 1500
        Check ((WpfSwitch) -eq $wpfBefore -and -not (Test-Path $wpfJournal)) "wpf watchdog: switch restored and journal removed after hard kill ($option)"
        Check (@(Get-CimInstance Win32_Process -Filter "Name='ghostspawn.exe'" | Where-Object { $_.CommandLine -match "--watchdog $($g.Id) " }).Count -eq 0) "wpf watchdog: no watchdog left for pid $($g.Id)"
    }

    # 4b. without a watchdog, the next run repairs the switch
    $env:GHOSTSPAWN_NO_WATCHDOG = '1'
    $g = Start-Process $Exe -ArgumentList @('-t', '30', '-s', "`"$work\killed.png`"", '--', 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$wide`"") -NoNewWindow -PassThru -RedirectStandardError "$work\k.err" -RedirectStandardOutput "$work\k.out"
    for ($i = 0; $i -lt 50 -and (WpfSwitch) -ne 1; $i++) { Start-Sleep -Milliseconds 100 }
    Check ((WpfSwitch) -eq 1) 'wpf repair: switch set while the --screenshot run is active'
    Stop-Process -Id $g.Id -Force; Start-Sleep -Milliseconds 500
    Remove-Item Env:GHOSTSPAWN_NO_WATCHDOG
    Check ((WpfSwitch) -eq 1 -and (Test-Path $wpfJournal)) 'wpf repair: after TerminateProcess(ghostspawn) the switch is still set and the journal exists'
    $log = & $Exe --verbose --timeout 2 -- cmd /c exit 0 2>&1 | ForEach-Object { "$_" }
    $log | Where-Object { $_ -match 'wpf:' } | ForEach-Object { "  $_" }
    Check ((WpfSwitch) -eq $wpfBefore -and -not (Test-Path $wpfJournal)) "wpf repair: next ghostspawn run restored the switch ('$(WpfSwitch)') and removed the journal"
}

if ($KeepImages) { "images kept in $work" } else { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
exit $failed
