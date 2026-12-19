# Runs OUTSIDE the MSIX sandbox (started by explorer through a shortcut, see cross-env-test.ps1).
# 1. Reports which marker files created inside the sandbox it can see.
# 2. Repairs the mute that the inside side left behind (journal written inside), with a normal ghostspawn run.
# 3. Leaves its own leftover: starts ghostspawn and force-kills it, for the inside side to repair.
param([string]$Id, [string]$Root, [string]$Exe, [string]$Out)
$ErrorActionPreference = 'Continue'
$env:GHOSTSPAWN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)
$env:GHOSTSPAWN_NO_WATCHDOG = '1'   # this test needs the leftover a kill leaves (the watchdog would clean it)
$journal = Join-Path $env:USERPROFILE '.ghostspawn\audio-journal.json'
$fixture = Join-Path $Root 'tests\fixtures\play-silence.ps1'
$r = [Collections.Generic.List[string]]::new()
$r.Add("outsidePid=$PID")
$r.Add("seesInsideProfileMarker=$(Test-Path (Join-Path $env:USERPROFILE ".ghostspawn\probe-$Id-inside.txt"))")
$r.Add("seesInsideLocalAppDataMarker=$(Test-Path (Join-Path $env:LOCALAPPDATA "GhostSpawnProbe-$Id\inside.txt"))")
$r.Add("journalBeforeRepair=$(if (Test-Path $journal) { (Get-Content $journal -Raw) -replace '\s+', ' ' } else { '<none>' })")

# -t 10: powershell.exe needs 2-4 s (more under load) to open its audio session; a shorter run can end before it.
& $Exe -v -t 10 -- powershell -NoProfile -ExecutionPolicy Bypass -File $fixture -Seconds 12 2>&1 |
    ForEach-Object { "$_" } | Where-Object { $_ -match 'audio: (muted|restored)' } | ForEach-Object { $r.Add("repairLog=$_") }
# Only powershell.exe counts: the journal may also hold real leftovers of the user's own killed runs.
$r.Add("journalAfterRepair=$((Test-Path $journal) -and ((Get-Content $journal -Raw) -match 'powershell\.exe'))")

$p = Start-Process $Exe -ArgumentList @('-t', '20', '--', 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$fixture`"", '-Seconds', '20') -WindowStyle Hidden -PassThru
# Kill only once ghostspawn has muted and journaled the app (its session takes 2-4 s to appear), never after a fixed sleep.
for ($i = 0; $i -lt 150 -and -not ((Test-Path $journal) -and (Get-Content $journal -Raw -ErrorAction SilentlyContinue) -match 'powershell\.exe'); $i++) { Start-Sleep -Milliseconds 100 }
Stop-Process -Id $p.Id -Force
Start-Sleep -Milliseconds 500
$r.Add("journalAfterOutsideKill=$(if (Test-Path $journal) { (Get-Content $journal -Raw) -replace '\s+', ' ' } else { '<none>' })")

Set-Content -Path $Out -Value $r -Encoding utf8
