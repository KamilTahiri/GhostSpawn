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
# The apps ghostspawn still has to unmute, as text. Not the raw file: its "released" list names apps that are done.
# Another run may be replacing the file at this moment: try again.
function JournalApps {
    for ($i = 0; $i -lt 20; $i++) {
        if (-not (Test-Path $journal)) { return '<none>' }
        try { $j = Get-Content $journal -Raw -ErrorAction Stop | ConvertFrom-Json; return (@($j.apps) + @($j.entries | ForEach-Object { $_.app }) | Where-Object { $_ }) -join ' ' }
        catch { Start-Sleep -Milliseconds 25 }
    }
    '<unreadable>'
}
$r = [Collections.Generic.List[string]]::new()
$r.Add("outsidePid=$PID")
$r.Add("seesInsideProfileMarker=$(Test-Path (Join-Path $env:USERPROFILE ".ghostspawn\probe-$Id-inside.txt"))")
$r.Add("seesInsideLocalAppDataMarker=$(Test-Path (Join-Path $env:LOCALAPPDATA "GhostSpawnProbe-$Id\inside.txt"))")
$r.Add("journalBeforeRepair=$(JournalApps)")

# -t 10: powershell.exe needs 2-4 s (more under load) to open its audio session; a shorter run can end before it.
& $Exe -v -t 10 -- powershell -NoProfile -ExecutionPolicy Bypass -File $fixture -Seconds 12 2>&1 |
    ForEach-Object { "$_" } | Where-Object { $_ -match 'audio: (muted|restored)' } | ForEach-Object { $r.Add("repairLog=$_") }
# Only powershell.exe counts: the journal may also hold real leftovers of the user's own killed runs.
$r.Add("journalAfterRepair=$((JournalApps) -match 'powershell\.exe')")

$p = Start-Process $Exe -ArgumentList @('-t', '20', '--', 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$fixture`"", '-Seconds', '20') -WindowStyle Hidden -PassThru
# Kill only once ghostspawn has muted and journaled the app (its session takes 2-4 s to appear), never after a fixed sleep.
for ($i = 0; $i -lt 150 -and -not ((JournalApps) -match 'powershell\.exe'); $i++) { Start-Sleep -Milliseconds 100 }
Stop-Process -Id $p.Id -Force
Start-Sleep -Milliseconds 500
$r.Add("journalAfterOutsideKill=$(JournalApps)")

Set-Content -Path $Out -Value $r -Encoding utf8
