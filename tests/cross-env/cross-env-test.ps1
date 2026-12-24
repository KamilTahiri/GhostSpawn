# Cross-environment journal test: a ghostspawn inside an MSIX sandbox (e.g. started by Claude Desktop) and a
# ghostspawn started from a normal terminal must use the same physical audio journal, so that a force-kill
# in one environment is repaired by the other. Run this from inside the sandbox (an agent shell).
# The "outside" side is started by explorer.exe through a minimized shortcut, which puts it outside the
# package's container; LOCALAPPDATA marker files prove it really is outside.
# Exit code = number of failed checks.
param([string]$Exe = "$PSScriptRoot\..\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe")
$ErrorActionPreference = 'Continue'
$env:GHOSTSPAWN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)
$env:GHOSTSPAWN_NO_WATCHDOG = '1'   # this test needs the leftovers a kill leaves (the watchdog would clean them)
Add-Type -Path "$PSScriptRoot\..\AudioSessions.cs"
$Exe = (Resolve-Path $Exe).Path
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$fixture = Join-Path $root 'tests\fixtures\play-silence.ps1'
$journal = Join-Path $env:USERPROFILE '.ghostspawn\audio-journal.json'
$id = [guid]::NewGuid().ToString('N').Substring(0, 8)
$work = Join-Path $root ".probe-$id"   # inside the project folder: never virtualized
New-Item -ItemType Directory -Force $work | Out-Null
$failed = 0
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
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }
# powershell.exe takes 2-4 s (more under load) to open its audio session: wait for it, never a fixed sleep.
function Normal-Run-Muted {
    $p = Start-Process powershell -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$fixture`"", '-Seconds', '8' -WindowStyle Hidden -PassThru
    $m = @()
    for ($i = 0; $i -lt 150 -and $m.Count -eq 0 -and -not $p.HasExited; $i++) {
        $m = @([GhostSpawnTests.AudioSessions]::List() | Where-Object { $_.Pid -eq $p.Id } | ForEach-Object { $_.Muted })
        if ($m.Count -eq 0) { Start-Sleep -Milliseconds 100 }
    }
    $p.WaitForExit(); return $m
}
# Waits until ghostspawn has muted the app and journaled it, so a kill leaves the leftover this test is about.
function Wait-Journaled {
    for ($i = 0; $i -lt 150; $i++) {
        if ((JournalApps) -match 'powershell\.exe') { return }
        Start-Sleep -Milliseconds 100
    }
}

# Markers created inside: the profile one must be visible outside, the LOCALAPPDATA one must not (if sandboxed).
New-Item -ItemType Directory -Force (Split-Path $journal) | Out-Null
Set-Content (Join-Path $env:USERPROFILE ".ghostspawn\probe-$id-inside.txt") 'inside'
New-Item -ItemType Directory -Force (Join-Path $env:LOCALAPPDATA "GhostSpawnProbe-$id") | Out-Null
Set-Content (Join-Path $env:LOCALAPPDATA "GhostSpawnProbe-$id\inside.txt") 'inside'
$sandboxed = @(Get-ChildItem "$env:LOCALAPPDATA\Packages\*\LocalCache\Local\GhostSpawnProbe-$id" -ErrorAction SilentlyContinue).Count -gt 0
"this shell is inside an MSIX sandbox (LOCALAPPDATA writes redirected): $sandboxed"

# 1. inside: force-kill a ghostspawn while it has powershell.exe muted
$g = Start-Process $Exe -ArgumentList @('-t', '20', '--', 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$fixture`"", '-Seconds', '20') -WindowStyle Hidden -PassThru
Wait-Journaled
Stop-Process -Id $g.Id -Force; Start-Sleep -Milliseconds 500
Check ((JournalApps) -match 'powershell\.exe') "inside kill: journal entry written to $journal"

# 2. outside: started by explorer through a shortcut (minimized, does not take focus)
$out = Join-Path $work 'outside-results.txt'
$lnk = Join-Path $work 'outside.lnk'
$ws = New-Object -ComObject WScript.Shell
$sc = $ws.CreateShortcut($lnk)
$sc.TargetPath = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
$sc.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$PSScriptRoot\outside.ps1`" -Id $id -Root `"$root`" -Exe `"$Exe`" -Out `"$out`""
$sc.WindowStyle = 7   # minimized, not activated
$sc.Save()
Start-Process "$env:WINDIR\explorer.exe" -ArgumentList "`"$lnk`""
$sw = [Diagnostics.Stopwatch]::StartNew()
while (-not (Test-Path $out) -and $sw.Elapsed.TotalSeconds -lt 90) { Start-Sleep -Milliseconds 500 }
Start-Sleep -Milliseconds 300
if (-not (Test-Path $out)) { Check $false 'outside side finished (no result file after 90 s)' }
else {
    $res = @{}; $repairLogs = @()
    foreach ($line in Get-Content $out) {
        $k, $v = $line -split '=', 2
        if ($k -eq 'repairLog') { $repairLogs += $v } else { $res[$k] = $v }
    }
    $repairLogs | ForEach-Object { "  outside: $_" }
    Check ($res.seesInsideProfileMarker -eq 'True') 'outside sees the file created inside under %USERPROFILE%\.ghostspawn (same physical file)'
    if ($sandboxed) {
        Check ($res.seesInsideLocalAppDataMarker -eq 'False') 'outside does NOT see the file created inside under %LOCALAPPDATA% (proves it runs outside the sandbox)'
    }
    Check ($res.journalBeforeRepair -match 'powershell\.exe') 'outside read the journal entry written by the inside kill'
    Check (@($repairLogs | Where-Object { $_ -match 'originally unmuted' }).Count -gt 0) 'outside run treated powershell.exe as originally unmuted (journal honoured)'
    Check ($res.journalAfterRepair -eq 'False') 'outside repair removed the powershell.exe journal entry'
    Check ($res.journalAfterOutsideKill -match 'powershell\.exe') 'outside kill: journal entry written (same file)'
}

# 3. inside: sees the outside entry and repairs it
Check ((JournalApps) -match 'powershell\.exe') 'inside sees the journal entry written by the outside kill'
# -t 10: powershell.exe needs 2-4 s (more under load) to open its audio session; a shorter run can end before it.
$log = & $Exe -v -t 10 -- powershell -NoProfile -ExecutionPolicy Bypass -File $fixture -Seconds 12 2>&1 | ForEach-Object { "$_" }
$log | Where-Object { $_ -match 'audio: muted' } | ForEach-Object { "  inside: $_" }
Check (@($log | Where-Object { $_ -match 'originally unmuted' }).Count -gt 0) 'inside run treated powershell.exe as originally unmuted (journal honoured)'
Check (-not ((JournalApps) -match 'powershell\.exe')) 'inside repair removed the powershell.exe journal entry'
$m = Normal-Run-Muted
Check ($m.Count -gt 0 -and -not ($m -contains $true)) "afterwards a normal powershell.exe is not muted ($($m -join ','))"

Remove-Item (Join-Path $env:USERPROFILE ".ghostspawn\probe-$id-inside.txt") -ErrorAction SilentlyContinue
Remove-Item (Join-Path $env:LOCALAPPDATA "GhostSpawnProbe-$id") -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
exit $failed
