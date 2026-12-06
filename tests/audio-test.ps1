# Audio muting tests for ghostrun. Exit code = number of failed checks.
# Uses tests\fixtures\play-silence.ps1 (a looping SILENT wav): it creates a real audio session, but nothing is audible.
# The MessageBox probe at the end (-MessageBoxProbe) plays one Windows error sound.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostRun\bin\Release\net10.0\win-x64\ghostrun.exe",
    [switch]$MessageBoxProbe,
    [switch]$SkipConcurrent   # skip section 4 (two copies of the same exe, ~1 min)
)
$ErrorActionPreference = 'Continue'
Add-Type -Path "$PSScriptRoot\AudioSessions.cs"
$Exe = (Resolve-Path $Exe).Path
$fixture = (Resolve-Path "$PSScriptRoot\fixtures\play-silence.ps1").Path
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }
function Sessions { [GhostRunTests.AudioSessions]::List() }
function MuteOf([uint32]$procId) { @(Sessions | Where-Object { $_.Pid -eq $procId } | ForEach-Object { $_.Muted }) }
function Start-Ghost([string[]]$ghostArgs, [string]$errFile) {
    $all = $ghostArgs + @('--', 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$fixture`"", '-Seconds', '20')
    Start-Process $Exe -ArgumentList $all -NoNewWindow -PassThru -RedirectStandardError $errFile -RedirectStandardOutput "$errFile.out"
}
function ChildPid([string]$errFile) {
    for ($i = 0; $i -lt 50; $i++) {
        $m = Select-String -Path $errFile -Pattern 'CreateProcessW -> pid (\d+)' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($m) { return [uint32]$m.Matches[0].Groups[1].Value }; Start-Sleep -Milliseconds 100
    }
}
function Normal-Run-Muted {
    # Run the same exe (powershell.exe) normally, outside ghostrun, and report whether its session starts muted.
    $p = Start-Process powershell -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$fixture`"", '-Seconds', '3' -WindowStyle Hidden -PassThru
    Start-Sleep -Milliseconds 1800
    $m = MuteOf $p.Id; $p.WaitForExit(); return $m
}
function Start-Outside([int]$seconds) {
    # A normal powershell.exe playing silence: the user's own copy of the exe ghostrun is running.
    Start-Process powershell -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$fixture`"", '-Seconds', "$seconds" -WindowStyle Hidden -PassThru
}
function Wait-Session([uint32]$procId) {
    for ($i = 0; $i -lt 80; $i++) { $m = MuteOf $procId; if ($m.Count) { return $m }; Start-Sleep -Milliseconds 50 }
    return @()
}
# Windows persists an app's mute a few seconds after it changes (measured 3-5 s); wait longer than that.
$PersistMs = 7000
function Reset-PersistedUnmuted {
    # Leaves powershell.exe's persisted mute state "unmuted", so each scenario starts from a known state.
    $p = Start-Outside 12; $m = Wait-Session $p.Id
    if ($m -contains $true) { $null = [GhostRunTests.AudioSessions]::SetMute([uint32]$p.Id, $false) }
    Start-Sleep -Milliseconds $PersistMs; Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
}
$tmp = Join-Path ([IO.Path]::GetTempPath()) "ghostrun-audio-$PID"; New-Item -ItemType Directory -Force $tmp | Out-Null

# --- 1. default: muted, others untouched, restored afterwards --------------------------------------
$othersBefore = @{}; Sessions | ForEach-Object { $othersBefore["$($_.Pid)|$($_.Device)"] = $_.Muted }
$g = Start-Ghost @('-v', '-t', '4') "$tmp\1.txt"; $child = ChildPid "$tmp\1.txt"
Start-Sleep -Milliseconds 2500
$m = MuteOf $child
Check ($m.Count -gt 0 -and -not ($m -contains $false)) "default: session of wrapped pid $child is muted ($($m -join ','))"
$changed = @(Sessions | Where-Object { $othersBefore.ContainsKey("$($_.Pid)|$($_.Device)") -and $othersBefore["$($_.Pid)|$($_.Device)"] -ne $_.Muted })
Check ($changed.Count -eq 0) "default: sessions of other apps unchanged ($($othersBefore.Count) checked)"
$g.WaitForExit()
$log1 = @(Get-Content "$tmp\1.txt")
$log1 | Where-Object { $_ -match 'audio:' } | ForEach-Object { "  $_" }
Check (@($log1 | Where-Object { $_ -match "muted session of pid $child .* via notification" }).Count -gt 0) "default: session was muted by the OnSessionCreated notification, not by polling"
$after = Normal-Run-Muted
Check ($after.Count -gt 0 -and -not ($after -contains $true)) "default: next normal powershell.exe is NOT muted (mute restored, $($after -join ','))"

# --- 2. --allow-audio ------------------------------------------------------------------------------
$g = Start-Ghost @('-v', '-t', '3', '--allow-audio') "$tmp\2.txt"; $child = ChildPid "$tmp\2.txt"
Start-Sleep -Milliseconds 2000
$m = MuteOf $child
Check ($m.Count -gt 0 -and -not ($m -contains $true)) "--allow-audio: session of pid $child is not muted ($($m -join ','))"
$g.WaitForExit()

# --- 3. ghostrun hard-killed while muted, repaired by the next run -----------------------------------
$g = Start-Ghost @('-v', '-t', '20') "$tmp\3.txt"; $child = ChildPid "$tmp\3.txt"
# Kill only after the mute happened (and was journaled): a fixed delay raced with a slow process start.
for ($i = 0; $i -lt 100 -and -not (Select-String -Path "$tmp\3.txt" -Pattern "muted session of pid $child " -Quiet -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
Start-Sleep -Milliseconds 300
Stop-Process -Id $g.Id -Force; Start-Sleep -Milliseconds 800
$journal = Join-Path $env:USERPROFILE '.ghostrun\audio-journal.json'
$entries = if (Test-Path $journal) { @((Get-Content $journal -Raw | ConvertFrom-Json).apps) } else { @() }
Check (@($entries | Where-Object { $_ -match 'powershell\.exe' }).Count -gt 0) "hard kill: journal entry for powershell.exe written to $journal"
# Resolve the (wildcard) folders first: Get-ChildItem -Recurse on a wildcard that matches nothing makes
# Windows PowerShell walk the whole Packages tree looking for that name.
$stray = @(Get-Item "$env:LOCALAPPDATA\GhostRun", "$env:LOCALAPPDATA\Packages\*\LocalCache\Local\GhostRun" -ErrorAction SilentlyContinue |
    ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Recurse -File -ErrorAction SilentlyContinue })
Check ($stray.Count -eq 0) "hard kill: no journal under %LOCALAPPDATA% (real or MSIX-redirected): $($stray.FullName -join ', ')"
Start-Sleep -Milliseconds $PersistMs   # Windows persists the mute a few seconds after it changes
$stuck = Normal-Run-Muted
"  after TerminateProcess(ghostrun), a normal powershell.exe starts muted: $($stuck -join ',') (expected: the mute persisted)"
$g = Start-Ghost @('-v', '-t', '3') "$tmp\4.txt"; $null = ChildPid "$tmp\4.txt"; $g.WaitForExit()
Get-Content "$tmp\4.txt" | Where-Object { $_ -match 'audio: muted' } | ForEach-Object { "  $_" }
$healed = Normal-Run-Muted
Check ($healed.Count -gt 0 -and -not ($healed -contains $true)) "hard kill: next ghostrun run repaired the leftover mute ($($healed -join ','))"
# Only this test's entry: the journal may also hold real leftovers of the user's own killed runs.
$left = if (Test-Path $journal) { @((Get-Content $journal -Raw | ConvertFrom-Json).apps | Where-Object { $_ -match 'powershell\.exe' }) } else { @() }
Check ($left.Count -eq 0) "hard kill: powershell.exe entry removed from the journal after the repair"

# --- 4. the same exe inside and outside ghostrun at the same time -----------------------------------
# Muting a session never changes other running sessions, but Windows persists the mute for the exe a few
# seconds later, so a copy the user starts while ghostrun runs would start muted. ghostrun unmutes it once.
if (-not $SkipConcurrent) {
    Reset-PersistedUnmuted

    # 4a/4b: outside copy already running (unmuted), then another started while ghostrun runs
    $outside = Start-Outside 40; $null = Wait-Session $outside.Id
    $g = Start-Ghost @('-v', '-t', '16') "$tmp\6.txt"; $child = ChildPid "$tmp\6.txt"
    $m = Wait-Session $child; Start-Sleep -Milliseconds 300
    Check ((MuteOf $child) -contains $true) "concurrent: ghostrun's session of pid $child is muted"
    Check (-not ((MuteOf $outside.Id) -contains $true)) "concurrent: already-open outside pid $($outside.Id) stays unmuted while ghostrun's copy is muted ($((MuteOf $outside.Id) -join ','))"
    Start-Sleep -Milliseconds $PersistMs   # the mute is persisted for powershell.exe by now
    Check (-not ((MuteOf $outside.Id) -contains $true)) "concurrent: already-open outside pid $($outside.Id) still unmuted after the mute was persisted"
    $late = Start-Outside 30; $null = Wait-Session $late.Id; Start-Sleep -Milliseconds 300
    $lateMute = MuteOf $late.Id
    Check ($lateMute.Count -gt 0 -and -not ($lateMute -contains $true)) "concurrent: outside pid $($late.Id) started while ghostrun runs is unmuted ($($lateMute -join ','))"
    Check ((MuteOf $child) -contains $true -and -not ((MuteOf $child) -contains $false)) "concurrent: ghostrun's session stays muted after that ($((MuteOf $child) -join ','))"
    # once only: the user's own mute of that copy is respected afterwards
    $null = [GhostRunTests.AudioSessions]::SetMute([uint32]$late.Id, $true); Start-Sleep -Milliseconds 2000
    Check ((MuteOf $late.Id) -contains $true) "concurrent: ghostrun does not undo the user muting pid $($late.Id) later"
    # Leave it muted: the "after exit" checks below then rely on ghostrun's own restore, not on this copy.
    $g.WaitForExit()
    $log6 = @(Get-Content "$tmp\6.txt")
    $log6 | Where-Object { $_ -match 'audio: (muted|unmuted|restored)' } | ForEach-Object { "  $_" }
    Check (@($log6 | Where-Object { $_ -match "unmuted new session of pid $($late.Id) " }).Count -gt 0) "concurrent: log shows the inherited mute of pid $($late.Id) was undone (so the scenario really happened)"

    # 4d: after ghostrun exits, a new outside copy is unmuted, at once and after the persistence delay
    $now = Normal-Run-Muted
    Check ($now.Count -gt 0 -and -not ($now -contains $true)) "after exit: outside copy started right away is unmuted ($($now -join ','))"
    Start-Sleep -Milliseconds $PersistMs
    $later = Normal-Run-Muted
    Check ($later.Count -gt 0 -and -not ($later -contains $true)) "after exit: outside copy started $($PersistMs / 1000) s later is unmuted ($($later -join ','))"
    Stop-Process -Id $outside.Id, $late.Id -Force -ErrorAction SilentlyContinue

    # 4c: outside copy the user had muted before ghostrun started is left muted
    $own = Start-Outside 40; $null = Wait-Session $own.Id
    $null = [GhostRunTests.AudioSessions]::SetMute([uint32]$own.Id, $true)
    Start-Sleep -Milliseconds $PersistMs   # the user's mute is the persisted state now
    $g = Start-Ghost @('-v', '-t', '14') "$tmp\7.txt"; $child = ChildPid "$tmp\7.txt"
    $null = Wait-Session $child; Start-Sleep -Milliseconds 1500
    Check ((MuteOf $own.Id) -contains $true) "user-muted: outside pid $($own.Id) muted before ghostrun stays muted ($((MuteOf $own.Id) -join ','))"
    $next = Start-Outside 20; $null = Wait-Session $next.Id; Start-Sleep -Milliseconds 1000
    Check ((MuteOf $next.Id) -contains $true) "user-muted: a new outside copy keeps the user's persisted mute ($((MuteOf $next.Id) -join ','))"
    $g.WaitForExit()
    Check ((MuteOf $own.Id) -contains $true) "user-muted: outside pid $($own.Id) still muted after ghostrun exits"
    $log7 = @(Get-Content "$tmp\7.txt")
    Check (@($log7 | Where-Object { $_ -match 'unmuted' -and $_ -notmatch 'restored' }).Count -eq 0) "user-muted: ghostrun unmuted nothing outside the job"
    Stop-Process -Id $own.Id, $next.Id -Force -ErrorAction SilentlyContinue
    Reset-PersistedUnmuted
}

# --- 5. MessageBox sound routing (optional, audible) --------------------------------------------------
if ($MessageBoxProbe) {
    $sys0 = @(Sessions | Where-Object IsSystemSounds | ForEach-Object { $_.Muted })
    $err = "$tmp\5.txt"
    $g = Start-Process $Exe -ArgumentList @('-v', '-t', '4', '--', 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSScriptRoot\fixtures\popup.ps1`"") -NoNewWindow -PassThru -RedirectStandardError $err -RedirectStandardOutput "$err.out"
    $child = ChildPid $err
    $sysPeak = 0.0; $ownSessions = 0
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 3500) {
        foreach ($s in Sessions) {
            if ($s.IsSystemSounds) { if ($s.Peak -gt $sysPeak) { $sysPeak = $s.Peak } }
            elseif ($s.Pid -eq $child) { $ownSessions++ }
        }
        Start-Sleep -Milliseconds 30
    }
    $g.WaitForExit()
    $sys1 = @(Sessions | Where-Object IsSystemSounds | ForEach-Object { $_.Muted })
    "  MessageBox: own session of pid $child seen: $($ownSessions -gt 0); System Sounds peak while it was open: {0:0.000}" -f $sysPeak
    Check (($sys0 -join ',') -eq ($sys1 -join ',')) "MessageBox: System Sounds session mute state untouched ($($sys1 -join ','))"
}

Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
exit $failed
