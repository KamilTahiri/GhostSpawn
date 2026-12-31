# Audio muting tests for ghostspawn. Exit code = number of failed checks.
# The app under test is a tiny console exe compiled at the start (tests\fixtures\SilencePlayer.cs): it loops a SILENT
# wav, so it creates a real audio session, but nothing is audible. Each section runs its own copy of it under a unique
# name (<section>_<guid>.exe): Windows remembers the mute per executable path, and on Windows 11 26200 the audio
# service updates that state asynchronously, so sections sharing one exe inherited each other's late updates.
# The MessageBox probe at the end (-MessageBoxProbe) plays one Windows error sound.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe",
    [switch]$MessageBoxProbe,
    [switch]$SkipConcurrent,  # skip section 4 (two copies of the same exe, ~1 min)
    # Run only these parts (comma-separated). They share nothing but the journal, so several instances of this script,
    # each with its own part, can run at the same time.
    [string]$Only = 'basic,toggle,late,watchdog,no-watchdog,tree-breakaway,tree-no-breakaway,tree-taskkill,tree-no-watchdog,concurrent,restart-kill-1-clean,restart-kill-1-killed,restart-kill-3-clean,restart-kill-3-killed,restart-clean,restart-outside'
)
$parts = $Only -split '[,\s]+' | Where-Object { $_ }
function Part([string]$name) { $parts -contains $name }
$ErrorActionPreference = 'Continue'
$env:GHOSTSPAWN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)
Add-Type -Path "$PSScriptRoot\AudioSessions.cs"
$Exe = (Resolve-Path $Exe).Path
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }
function Sessions { [GhostSpawnTests.AudioSessions]::List() }
function MuteOf([uint32]$procId) { @(Sessions | Where-Object { $_.Pid -eq $procId } | ForEach-Object { $_.Muted }) }

# The app under test: compiled once, copied to a unique name per section (New-App). $App is the current section's
# copy, $AppName its file name (what ghostspawn's journal and log use), $AppRx that name as a regex.
$appDir = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-audio-apps-$PID"
New-Item -ItemType Directory -Force $appDir | Out-Null
$player = Join-Path $appDir 'SilencePlayer.exe'
Add-Type -Path "$PSScriptRoot\fixtures\SilencePlayer.cs" -OutputAssembly $player -OutputType ConsoleApplication
function New-App([string]$section) {
    $script:AppName = "$($section -replace '[^A-Za-z0-9]+', '-')_$([guid]::NewGuid().ToString('N')).exe"
    $script:App = Join-Path $appDir $script:AppName
    Copy-Item $player $script:App
    $script:AppRx = [regex]::Escape($script:AppName)
}
function Remove-Apps {
    # Ends any copy still running, deletes the copies and Windows' per-app audio entries for them.
    Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($appDir, [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue
    $store = 'HKCU:\SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore'
    $dirRx = [regex]::Escape((Split-Path $appDir -Leaf))
    Get-ChildItem $store -ErrorAction SilentlyContinue | Where-Object { "$((Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).'(default)')" -match $dirRx } |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 20 -and (Test-Path $appDir); $i++) { Remove-Item $appDir -Recurse -Force -ErrorAction SilentlyContinue; if (Test-Path $appDir) { Start-Sleep -Milliseconds 250 } }
}
function Start-Ghost([string[]]$ghostArgs, [string]$errFile, [string[]]$appArgs = @('20')) {
    $all = $ghostArgs + @('--', "`"$App`"") + $appArgs
    $p = Start-Process $Exe -ArgumentList $all -NoNewWindow -PassThru -RedirectStandardError $errFile -RedirectStandardOutput "$errFile.out"
    $null = $p.Handle   # cache the handle so ExitCode is available after the exit
    $p
}
function ChildPid([string]$errFile) {
    for ($i = 0; $i -lt 50; $i++) {
        if (Test-Path $errFile) {
            $m = Select-String -Path $errFile -Pattern 'CreateProcessW -> pid (\d+)' -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($m) { return [uint32]$m.Matches[0].Groups[1].Value }
        }
        Start-Sleep -Milliseconds 100
    }
}
function Normal-Run-Muted {
    # Run the same exe ($App) normally, outside ghostspawn, and report whether its session starts muted.
    # The session appears 0.3-3 s after the start, depending on load: wait for it, then for the exit.
    $p = Start-Outside 3
    $m = Wait-Session $p.Id; $p.WaitForExit(); return $m
}
function Start-Outside([int]$seconds) {
    # A normal copy of $App playing silence: the user's own copy of the exe ghostspawn is running.
    Start-Process $App -ArgumentList "$seconds" -WindowStyle Hidden -PassThru
}
function Wait-Session([uint32]$procId) {
    # Polls until the process's first audio session exists: up to 15 s, it can take seconds on a loaded machine.
    for ($i = 0; $i -lt 300; $i++) { $m = MuteOf $procId; if ($m.Count) { return $m }; Start-Sleep -Milliseconds 50 }
    return @()
}
function Wait-Muted([uint32]$procId) {
    # A session can be seen in the half-millisecond between its creation and ghostspawn's mute: wait for the mute
    # (up to 5 s) before judging, and return what was last seen.
    $m = Wait-Session $procId
    for ($i = 0; $i -lt 100 -and $m.Count -and -not ($m -contains $true); $i++) { Start-Sleep -Milliseconds 50; $m = MuteOf $procId }
    return $m
}
# Windows persists an app's mute a few seconds after it changes (measured 3-5 s); wait longer than that.
$PersistMs = 7000
$tmp = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-audio-$PID"; New-Item -ItemType Directory -Force $tmp | Out-Null

# Every section below starts with New-App: a copy of the test app under a name Windows has never seen, so it starts
# with no remembered mute and no state from an earlier section. The finally block at the end removes the copies.
try {

# --- 1. default: muted, others untouched, restored afterwards --------------------------------------
if (Part 'basic') {
New-App 'default'
$othersBefore = @{}; Sessions | ForEach-Object { $othersBefore["$($_.Pid)|$($_.Device)"] = $_.Muted }
$g = Start-Ghost @('-v', '-t', '6') "$tmp\1.txt"; $child = ChildPid "$tmp\1.txt"
$m = Wait-Muted $child
Check ($m.Count -gt 0 -and -not ($m -contains $false)) "default: session of wrapped pid $child is muted ($($m -join ','))"
# (not the test apps of another instance of this script: that one mutes and unmutes them itself)
$changed = @(Sessions | Where-Object { $_.SessionId -notmatch 'ghostspawn-audio-apps-' -and $othersBefore.ContainsKey("$($_.Pid)|$($_.Device)") -and $othersBefore["$($_.Pid)|$($_.Device)"] -ne $_.Muted })
Check ($changed.Count -eq 0) "default: sessions of other apps unchanged ($($othersBefore.Count) checked)"
$g.WaitForExit()
$log1 = @(Get-Content "$tmp\1.txt")
$log1 | Where-Object { $_ -match 'audio:' } | ForEach-Object { "  $_" }
Check (@($log1 | Where-Object { $_ -match "muted session of pid $child .* via notification" }).Count -gt 0) "default: session was muted by the OnSessionCreated notification, not by polling"
$after = Normal-Run-Muted
Check ($after.Count -gt 0 -and -not ($after -contains $true)) "default: next normal copy of the app is NOT muted (mute restored, $($after -join ','))"

# --- 2. --allow-audio ------------------------------------------------------------------------------
New-App 'allow-audio'
$g = Start-Ghost @('-v', '-t', '10', '--allow-audio') "$tmp\2.txt"; $child = ChildPid "$tmp\2.txt"   # room for a slow session start
$m = Wait-Session $child
Check ($m.Count -gt 0 -and -not ($m -contains $true)) "--allow-audio: session of pid $child is not muted ($($m -join ','))"
$g.WaitForExit()

}

# --- 2b. live Mute / Unmute (what the tray flyout's toggle does: it sets the run's named events) -------------------
$runsDir = Join-Path $env:USERPROFILE '.ghostspawn\runs'
function RunEntry($proc) { for ($i = 0; $i -lt 50; $i++) { $e = Get-ChildItem $runsDir -Filter "$($proc.Id).*.job" -ErrorAction SilentlyContinue | Select-Object -First 1; if ($e) { return $e }; Start-Sleep -Milliseconds 100 } }
function Signal($proc, [string]$kind) {
    $e = RunEntry $proc; $h = $null
    if ($e -and [Threading.EventWaitHandle]::TryOpenExisting("Local\GhostSpawn.$kind.$($proc.Id).$($e.BaseName.Split('.')[1])", [ref]$h)) { $null = $h.Set(); $h.Dispose(); return $true }
    return $false
}
function InfoAudio($proc) { $e = RunEntry $proc; if ($e) { "$(@(Get-Content ([IO.Path]::ChangeExtension($e.FullName, '.info')) -ErrorAction SilentlyContinue) | Where-Object { $_ -match '^audio=' })" -replace '^audio=' } }
# The run publishes its state just after the change, later on a loaded machine: poll for up to 5 s.
function Wait-Info($proc, [string]$state) { for ($i = 0; $i -lt 100 -and (InfoAudio $proc) -ne $state; $i++) { Start-Sleep -Milliseconds 50 }; InfoAudio $proc }
function Wait-State([uint32]$procId, [bool]$muted) {
    for ($i = 0; $i -lt 60; $i++) { $m = MuteOf $procId; if ($m.Count -and -not ($m -contains (-not $muted))) { return $m }; Start-Sleep -Milliseconds 50 }
    return MuteOf $procId
}
$journal = Join-Path $env:USERPROFILE '.ghostspawn\audio-journal.json'
# Apps ghostspawn still has to unmute: owned entries and ownerless leftovers. ("released" lists apps that are done.)
# A parallel run may be replacing the file at this moment: try again, never take that for "no entry".
function JournalApps {
    for ($i = 0; Test-Path $journal; $i++) {
        try { $j = Get-Content $journal -Raw -ErrorAction Stop | ConvertFrom-Json; return @(@($j.apps) + @($j.entries | ForEach-Object { $_.app }) | Where-Object { $_ }) }
        catch { if ($i -ge 40) { throw }; Start-Sleep -Milliseconds 25 }
    }
    @()
}
function AppInJournal { @(JournalApps | Where-Object { $_ -match $AppRx }).Count -gt 0 }

if (Part 'toggle') {
New-App 'toggle'
$g = Start-Ghost @('-v', '-t', '30') "$tmp\t1.txt" @('30'); $child = ChildPid "$tmp\t1.txt"
$m = Wait-Muted $child
Check ($m.Count -gt 0 -and -not ($m -contains $false)) "toggle: starts muted ($($m -join ',')), .info says '$(InfoAudio $g)'"
$ok = Signal $g 'Unmute'; $m = Wait-State $child $false
Check ($ok -and $m.Count -gt 0 -and -not ($m -contains $true)) "toggle: the Unmute event unmutes the running session ($($m -join ','))"
Check ((Wait-Info $g 'unmuted') -eq 'unmuted') "toggle: the run publishes audio=unmuted for the flyout ('$(InfoAudio $g)')"
$ok = Signal $g 'Mute'; $m = Wait-State $child $true
Check ($ok -and $m.Count -gt 0 -and -not ($m -contains $false)) "toggle: the Mute event mutes it again ($($m -join ','))"
Check ((Wait-Info $g 'muted') -eq 'muted') "toggle: the run publishes audio=muted again ('$(InfoAudio $g)')"
$null = Signal $g 'Unmute'; $null = Wait-State $child $false; $null = Signal $g 'Mute'; $null = Wait-State $child $true   # toggled 4 times in all
$null = Signal $g 'Stop'; $g.WaitForExit()
Check ($g.ExitCode -eq 130) "toggle: the run stops with 130 (got $($g.ExitCode))"
Check (-not (AppInJournal)) "toggle: no journal entry left for the app after toggling"
$after = Normal-Run-Muted
Check ($after.Count -gt 0 -and -not ($after -contains $true)) "toggle: next normal copy of the app is NOT muted ($($after -join ','))"

New-App 'toggle-allow'
$g = Start-Ghost @('-v', '-t', '30', '-a') "$tmp\t2.txt" @('30'); $child = ChildPid "$tmp\t2.txt"
$m = Wait-Session $child; Start-Sleep -Milliseconds 300; $m = MuteOf $child
Check ($m.Count -gt 0 -and -not ($m -contains $true) -and (InfoAudio $g) -eq 'unmuted') "toggle -a: starts unmuted, .info audio=$(InfoAudio $g) ($($m -join ','))"
$ok = Signal $g 'Mute'; $m = Wait-State $child $true
Check ($ok -and $m.Count -gt 0 -and -not ($m -contains $false)) "toggle -a: the Mute event mutes a run started with --allow-audio ($($m -join ','))"
for ($i = 0; $i -lt 100 -and -not (AppInJournal); $i++) { Start-Sleep -Milliseconds 50 }
Check (AppInJournal) "toggle -a: that mute is journaled (so a kill still gets it restored)"
$null = Signal $g 'Stop'; $g.WaitForExit()
Check (-not (AppInJournal)) "toggle -a: journal clean after the run"
$after = Normal-Run-Muted
Check ($after.Count -gt 0 -and -not ($after -contains $true)) "toggle -a: next normal copy of the app is NOT muted ($($after -join ','))"
$tlog = @(Get-Content "$tmp\t1.txt", "$tmp\t2.txt")
$toggles = @($tlog | Where-Object { $_ -match '^ghostspawn: audio (un)?muted from the tray icon' }).Count
Check ($toggles -eq 5) "toggle: stderr reports each of the 5 toggles ($toggles)"

}

# --- 2c. a session opened long after the start (a playtest minutes in) is muted by the notification ----------------
if (Part 'late') {
New-App 'delayed'
$g = Start-Ghost @('-v', '-t', '14') "$tmp\d.txt" @('6', '--delay', '5000'); $child = ChildPid "$tmp\d.txt"
Start-Sleep -Milliseconds 3500
Check ((MuteOf $child).Count -eq 0) "delayed: no session yet 3.5 s after the start"
$m = Wait-Muted $child
Check ($m.Count -gt 0 -and -not ($m -contains $false)) "delayed: the session opened ~5 s in is muted ($($m -join ','))"
$g.WaitForExit()
$dl = Select-String -Path "$tmp\d.txt" -Pattern "muted session of pid $child .* via notification at \+(\d+) ms" | Select-Object -First 1
$at = if ($dl) { [int]$dl.Matches[0].Groups[1].Value } else { -1 }
Check ($at -ge 4000) "delayed: caught by the OnSessionCreated notification at +$at ms"

# --- 2d. audio from a child process of the wrapped command ----------------------------------------------------------
New-App 'child'
$g = Start-Ghost @('-v', '-t', '12') "$tmp\c.txt" @('8', '--child'); $parent = ChildPid "$tmp\c.txt"
$grand = $null
for ($i = 0; $i -lt 50 -and -not $grand; $i++) { $l = Select-String -Path "$tmp\c.txt.out" -Pattern 'started child pid (\d+)' -ErrorAction SilentlyContinue | Select-Object -First 1; if ($l) { $grand = [uint32]$l.Matches[0].Groups[1].Value } else { Start-Sleep -Milliseconds 100 } }
$m = if ($grand) { Wait-Muted $grand } else { @() }
Check ($grand -and $m.Count -gt 0 -and -not ($m -contains $false)) "child: the session of child pid $grand (started by pid $parent) is muted ($($m -join ','))"
$g.WaitForExit()
Check (-not (AppInJournal)) "child: journal clean after the run"
$after = Normal-Run-Muted
Check ($after.Count -gt 0 -and -not ($after -contains $true)) "child: next normal copy of the app is NOT muted ($($after -join ','))"

}

# --- 3. ghostspawn hard-killed while muted ----------------------------------------------------------------
function Wait-Log([string]$file, [string]$pattern) {
    for ($i = 0; $i -lt 200 -and -not (Select-String -Path $file -Pattern $pattern -Quiet -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
}
# The watchdogs of the run that wrote this log (its desktop is named after its pid), not those of parallel runs.
function Watchdogs([string]$errFile) {
    $line = Select-String -Path $errFile -Pattern 'GhostSpawn_(\d+)_' | Select-Object -First 1
    if (-not $line) { throw "no ghostspawn pid in $errFile" }
    $run = $line.Matches[0].Groups[1].Value
    @(Get-CimInstance Win32_Process -Filter "Name='ghostspawn.exe'" | Where-Object { $_.CommandLine -match "--watchdog $run " })
}
$wdLog = Join-Path $env:USERPROFILE '.ghostspawn\watchdog.log'
if (Part 'watchdog') {
New-App '3a'

# 3a. the watchdog undoes the mute right away, without another ghostspawn run
$g = Start-Ghost @('-v', '-t', '20') "$tmp\3.txt"; $child = ChildPid "$tmp\3.txt"
Wait-Log "$tmp\3.txt" 'watchdog pid \d+ started'   # it starts right after the mute is journaled
$wdLine = Select-String -Path "$tmp\3.txt" -Pattern 'watchdog pid (\d+) started.*' | Select-Object -First 1
Check ($wdLine -and $wdLine.Line -match 'ready') "watchdog: started and ready ($(if ($wdLine) { $wdLine.Matches[0].Value } else { 'no log line' }))"
$wdPid = if ($wdLine) { [int]$wdLine.Matches[0].Groups[1].Value } else { 0 }
Check (@(JournalApps | Where-Object { $_ -match $AppRx }).Count -gt 0) "watchdog: journal entry for the app written to $journal"
Start-Sleep -Milliseconds $PersistMs   # Windows has persisted the mute for the app by now
Stop-Process -Id $g.Id -Force
$wdProc = if ($wdPid) { Get-Process -Id $wdPid -ErrorAction SilentlyContinue }
$wdDone = (-not $wdProc) -or $wdProc.WaitForExit(20000)   # it unmutes, cleans the journal and exits
Check ($wdDone -and @(JournalApps | Where-Object { $_ -match $AppRx }).Count -eq 0) "watchdog: the app's entry gone from the journal once the watchdog has finished"
$m = Normal-Run-Muted
# Asserted strictly: with its own exe per section this held in 10 of 10 suites. (When every section used powershell.exe,
# late commits of an earlier section's state made it fail in about 2 of 10.)
Check ($m.Count -gt 0 -and -not ($m -contains $true)) "watchdog (force-kill): a normal copy of the app started after the watchdog finished is NOT muted ($($m -join ','))"
Check ($wdPid -gt 0 -and -not (Get-Process -Id $wdPid -ErrorAction SilentlyContinue)) "watchdog: pid $wdPid has exited"
Check ((Watchdogs "$tmp\3.txt").Count -eq 0) "watchdog: no ghostspawn --watchdog process of the run left"
Check (-not (Get-Process -Id $child -ErrorAction SilentlyContinue)) "watchdog: the wrapped pid $child was killed too"
if (Test-Path $wdLog) { Get-Content $wdLog -Tail 4 | ForEach-Object { "  $_" } }

# 3b. a clean exit leaves the watchdog nothing to do: it exits with ghostspawn
New-App '3b'
$g = Start-Ghost @('-v', '-t', '3') "$tmp\3b.txt"; $null = ChildPid "$tmp\3b.txt"; $g.WaitForExit()
for ($i = 0; $i -lt 50 -and (Watchdogs "$tmp\3b.txt").Count -gt 0; $i++) { Start-Sleep -Milliseconds 100 }   # up to 5 s
Check ((Watchdogs "$tmp\3b.txt").Count -eq 0) "watchdog: exits together with a ghostspawn that exits normally"

}

# 3c. without a watchdog (GHOSTSPAWN_NO_WATCHDOG=1), the next ghostspawn run repairs the leftover
if (Part 'no-watchdog') {
New-App '3c'
$env:GHOSTSPAWN_NO_WATCHDOG = '1'
$g = Start-Ghost @('-v', '-t', '20') "$tmp\3c.txt"; $child = ChildPid "$tmp\3c.txt"
Wait-Log "$tmp\3c.txt" "muted session of pid $child "
Check (Select-String -Path "$tmp\3c.txt" -Pattern "muted session of pid $child " -Quiet) "no watchdog: ghostspawn muted pid $child before the kill"
Start-Sleep -Milliseconds 300
Stop-Process -Id $g.Id -Force; Start-Sleep -Milliseconds 800
Remove-Item Env:GHOSTSPAWN_NO_WATCHDOG
Check (@(JournalApps | Where-Object { $_ -match $AppRx }).Count -gt 0) "no watchdog: journal entry for the app left after the kill"
# Resolve the (wildcard) folders first: Get-ChildItem -Recurse on a wildcard that matches nothing makes
# Windows PowerShell walk the whole Packages tree looking for that name.
$stray = @(Get-Item "$env:LOCALAPPDATA\GhostSpawn", "$env:LOCALAPPDATA\Packages\*\LocalCache\Local\GhostSpawn" -ErrorAction SilentlyContinue |
    ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Recurse -File -ErrorAction SilentlyContinue })
Check ($stray.Count -eq 0) "no watchdog: no journal under %LOCALAPPDATA% (real or MSIX-redirected): $($stray.FullName -join ', ')"
Start-Sleep -Milliseconds $PersistMs   # Windows persists the mute a few seconds after it changes
$stuck = Normal-Run-Muted
"  after TerminateProcess(ghostspawn) without a watchdog, a normal copy of the app starts muted: $($stuck -join ',') (expected: the mute persisted)"
$g = Start-Ghost @('-v', '-t', '3') "$tmp\4.txt"; $null = ChildPid "$tmp\4.txt"; $g.WaitForExit()
Get-Content "$tmp\4.txt" | Where-Object { $_ -match 'audio: muted' } | ForEach-Object { "  $_" }
$healed = Normal-Run-Muted
Check ($healed.Count -gt 0 -and -not ($healed -contains $true)) "no watchdog: next ghostspawn run repaired the leftover mute ($($healed -join ','))"
# Only this test's entry: the journal may also hold real leftovers of the user's own killed runs.
Check (@(JournalApps | Where-Object { $_ -match $AppRx }).Count -eq 0) "no watchdog: the app's entry removed from the journal after the repair"

}

# 3d. true tree-kill, as an AI agent stops a command: everything it started dies at once, after Windows has persisted
# the mute. Either its Job Object is terminated (one that allows breakaway, and one that forbids it), or the process tree
# is walked by parent pid (taskkill /T). The watchdog must survive all three:
# outside the job and the process tree, and under Explorer only where the job forbids breakaway, or where this shell runs in
# a packaged app's container, so that ghostspawn does not see the real registry entry (own-copy-test.ps1 covers what follows).
#
# Where Windows keeps the mute a new session of the app starts with depends on the build (see GhostSpawn\PersistedMute.cs):
#  * older Windows 11 builds: the registry (PropertyStore value 5), which ghostspawn keeps at "unmuted" while it runs;
#  * builds measured from 2026-12-12: the audio service's memory. A process that dies muted is recorded as muted at
#    once, and only a session of the app itself can undo that: the watchdog unmutes the expired session once the
#    service has expired it, and exits after the service's next commit (~5 s).
# Run this from a shell whose own job allows breakaway: a stricter one also decides where the watchdog can go.
# So with a surviving watchdog, a copy started once the watchdog has exited must be unmuted (waited for as an event,
# not a delay). Without a watchdog nothing alive can undo it on the newer builds: reported, not asserted;
# 3e asserts that the next ghostspawn run of the app repairs it.
Add-Type -Path "$PSScriptRoot\TreeJob.cs"
Add-Type -Path "$PSScriptRoot\OutsideContainer.cs"
$inContainer = [GhostSpawnTests.OutsideContainer]::CallerIsInside()
Add-Type @'
using System; using System.Diagnostics; using System.Runtime.InteropServices; using System.Threading; using Microsoft.Win32;
namespace GhostSpawnTests {
  public static class Store {
    [DllImport("advapi32.dll")] static extern int RegQueryInfoKey(IntPtr h, IntPtr c, IntPtr cc, IntPtr r, IntPtr sk, IntPtr msk, IntPtr mc, IntPtr v, IntPtr mvn, IntPtr mvl, IntPtr sd, out long ft);
    const string Path = @"SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore";
    static long LastWrite(string exe) {
      long latest = 0;
      using (var s = Registry.CurrentUser.OpenSubKey(Path)) {
        if (s == null) return 0;
        foreach (var n in s.GetSubKeyNames()) {
          using (var e = s.OpenSubKey(n)) { var id = e == null ? null : e.GetValue(null) as string; if (id == null || id.IndexOf(exe, StringComparison.OrdinalIgnoreCase) < 0) continue; }
          using (var p = s.OpenSubKey(n + @"\{219ED5A0-9CBF-4F3A-B927-37C9E5C5F14F}")) {
            long ft; if (p != null && RegQueryInfoKey(p.Handle.DangerousGetHandle(), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out ft) == 0) latest = Math.Max(latest, ft);
          }
        }
      }
      return latest;
    }
    /// <summary>Milliseconds until an entry of <paramref name="exe"/> is rewritten after <paramref name="sinceUtc"/>, or -1 after the timeout.</summary>
    public static long WaitForRewrite(string exe, DateTime sinceUtc, int timeoutMs) {
      var sw = Stopwatch.StartNew(); long since = sinceUtc.ToFileTimeUtc();
      while (sw.ElapsedMilliseconds < timeoutMs) { 
        try { if (LastWrite(exe) >= since) return sw.ElapsedMilliseconds; }
        catch (System.IO.IOException) { } // entries were deleted while listing them (another instance's cleanup): look again
        Thread.Sleep(50);
      }
      return -1;
    }
  }
}
'@
$store ='HKCU:\SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore'
function RegistryMutes {
    # entries of the app whose persisted mute (value 5, VT_BOOL at bytes 8-9) is set
    @(Get-ChildItem $store -ErrorAction SilentlyContinue | Where-Object { "$((Get-ItemProperty $_.PSPath).'(default)')" -match $AppRx } | ForEach-Object {
        $v = (Get-ItemProperty (Join-Path $_.PSPath '{219ED5A0-9CBF-4F3A-B927-37C9E5C5F14F}') -ErrorAction SilentlyContinue).'5'
        if ($v -and $v.Length -ge 10 -and ($v[8] -ne 0 -or $v[9] -ne 0)) { $_.PSChildName }
    })
}
function Wait-WatchdogOf([string]$errFile, [int]$ms) {
    # The run logs its watchdog's pid; wait on that process itself (a WMI process query can miss it during a tree-kill).
    $line = Select-String -Path $errFile -Pattern 'watchdog pid (\d+) started' | Select-Object -First 1
    if (-not $line) { return $null }
    $wd = Get-Process -Id ([int]$line.Matches[0].Groups[1].Value) -ErrorAction SilentlyContinue
    $sw = [Diagnostics.Stopwatch]::StartNew()
    if ($wd -and -not $wd.WaitForExit($ms)) { return -1 }
    $sw.ElapsedMilliseconds
}
foreach ($kind in 'tree-breakaway', 'tree-no-breakaway', 'tree-taskkill', 'tree-no-watchdog') {
    if (-not (Part $kind)) { continue }
    $watched = $kind -ne 'tree-no-watchdog'
    New-App $kind
    $err = "$tmp\3d-$kind.txt"
    $job = New-Object GhostSpawnTests.TreeJob ($kind -in 'tree-breakaway', 'tree-taskkill')
    if (-not $watched) { $env:GHOSTSPAWN_NO_WATCHDOG = '1' }
    $root = $job.Start("cmd.exe /d /s /c `"`"$Exe`" -v -t 60 -- `"$App`" 60 2>`"$err`" >`"$err.out`"`"")
    Remove-Item Env:GHOSTSPAWN_NO_WATCHDOG -ErrorAction SilentlyContinue
    $child = ChildPid $err
    $m = Wait-Muted $child
    Check ($m -contains $true) "${kind}: session of pid $child is muted ($($m -join ','))"
    if ($watched) {
        Wait-Log $err 'watchdog pid \d+ started'
        $line = Select-String -Path $err -Pattern 'watchdog pid \d+ started.*' | Select-Object -First 1
        $where = if ($inContainer) { "private copy here: under Explorer" } elseif ($kind -eq 'tree-no-breakaway') { 'breakaway not allowed: under Explorer' } else { "outside the caller's job and process tree" }
        Check ($line -and $line.Line -match "$where.*, ready") "${kind}: the watchdog runs where it should ($(if ($line) { $line.Matches[0].Value }))"
    }
    Start-Sleep -Milliseconds $PersistMs   # past the audio service's commit of the mute (~5 s)
    $reg = RegistryMutes
    Check ($reg.Count -eq 0) "${kind}: no persisted mute in the registry while the app stays muted ($(if ($reg.Count) { $reg -join ', ' } else { 'cleared by ghostspawn, or not stored there on this build' }))"
    Check ((MuteOf $child) -contains $true) "${kind}: the wrapped app is still muted after that ($((MuteOf $child) -join ','))"
    if ($kind -eq 'tree-taskkill') { $null = taskkill.exe /T /F /PID $root 2>&1 } else { $job.Terminate() }
    if ($watched) {
        $wdMs = Wait-WatchdogOf $err 20000
        Check ($null -ne $wdMs -and $wdMs -ge 0) "${kind}: the watchdog finished $wdMs ms after the kill"
        $p = Start-Outside 4
        $m = Wait-Session $p.Id
        Check ($m.Count -gt 0 -and -not ($m -contains $true)) "${kind}: a normal copy of the app started once the watchdog has finished is NOT muted ($($m -join ','))"
        Check (@(JournalApps | Where-Object { $_ -match $AppRx }).Count -eq 0) "${kind}: the watchdog removed the journal entry"
        if (Test-Path $wdLog) { Get-Content $wdLog | Where-Object { $_ -match $AppRx } | ForEach-Object { "  $_" } }
    }
    else {
        $p = Start-Outside 4
        $m = Wait-Session $p.Id
        "  INFO ${kind}: a normal copy of the app started right after the kill is muted=$($m -join ',') " +
            "(older builds: False, via the registry guard; in-memory builds: True until the next ghostspawn run of the app, see 3e)"
    }
    Check ((Watchdogs $err).Count -eq 0) "${kind}: no ghostspawn --watchdog process of the run left"
    $p.WaitForExit(); $job.Dispose()
    Check (-not (Get-Process -Id $child -ErrorAction SilentlyContinue)) "${kind}: wrapped pid $child was killed with the tree"
}
# 3e. The next ghostspawn run of the app repairs what a tree-kill without a watchdog left: its journal entry, and on
# in-memory builds the mute itself (it unmutes its own expired session after the service has expired it).
if (Part 'tree-no-watchdog') {
$g = Start-Ghost @('-v', '-t', '3') "$tmp\3e.txt"; $null = ChildPid "$tmp\3e.txt"; $g.WaitForExit()
$exited = [DateTime]::UtcNow
Get-Content "$tmp\3e.txt" | Where-Object { $_ -match 'audio: (muted|waited|the audio|no commit|restored)|released' } | ForEach-Object { "  $_" }
Check (@(JournalApps | Where-Object { $_ -match $AppRx }).Count -eq 0) "tree-kill: the next ghostspawn run cleaned the journal"
# On in-memory builds, the run's unmute of its killed (muted) session reaches new copies at the audio service's next
# commit, which rewrites the app's PropertyStore entry: wait for that signal (or 8 s if it was applied at once already).
$committed = [GhostSpawnTests.Store]::WaitForRewrite($AppName, $exited, 8000)
"  audio service commit after the repair run: $(if ($committed -ge 0) { "$committed ms after ghostspawn exited" } else { 'none within 8 s (applied at once)' })"
$m = Normal-Run-Muted
Check ($m.Count -gt 0 -and -not ($m -contains $true)) "tree-kill: a normal copy of the app after the next ghostspawn run is NOT muted ($($m -join ','))"

}

# --- 4. the same exe inside and outside ghostspawn at the same time -----------------------------------
# Muting a session never changes other running sessions, but Windows persists the mute for the exe a few
# seconds later, so a copy the user starts while ghostspawn runs would start muted. ghostspawn unmutes it once.
if ((Part 'concurrent') -and -not $SkipConcurrent) {
    New-App 'concurrent'

    # 4a/4b: outside copy already running (unmuted), then another started while ghostspawn runs
    $outside = Start-Outside 40; $null = Wait-Session $outside.Id
    $g = Start-Ghost @('-v', '-t', '16') "$tmp\6.txt"; $child = ChildPid "$tmp\6.txt"
    $m = Wait-Session $child; Start-Sleep -Milliseconds 300
    Check ((MuteOf $child) -contains $true) "concurrent: ghostspawn's session of pid $child is muted"
    Check (-not ((MuteOf $outside.Id) -contains $true)) "concurrent: already-open outside pid $($outside.Id) stays unmuted while ghostspawn's copy is muted ($((MuteOf $outside.Id) -join ','))"
    Start-Sleep -Milliseconds $PersistMs   # the mute is persisted for the app by now
    Check (-not ((MuteOf $outside.Id) -contains $true)) "concurrent: already-open outside pid $($outside.Id) still unmuted after the mute was persisted"
    $late = Start-Outside 30; $null = Wait-Session $late.Id; Start-Sleep -Milliseconds 300
    $lateMute = MuteOf $late.Id
    Check ($lateMute.Count -gt 0 -and -not ($lateMute -contains $true)) "concurrent: outside pid $($late.Id) started while ghostspawn runs is unmuted ($($lateMute -join ','))"
    Check ((MuteOf $child) -contains $true -and -not ((MuteOf $child) -contains $false)) "concurrent: ghostspawn's session stays muted after that ($((MuteOf $child) -join ','))"
    # once only: the user's own mute of that copy is respected afterwards
    $null = [GhostSpawnTests.AudioSessions]::SetMute([uint32]$late.Id, $true); Start-Sleep -Milliseconds 2000
    Check ((MuteOf $late.Id) -contains $true) "concurrent: ghostspawn does not undo the user muting pid $($late.Id) later"
    # Then the user closes that copy, before ghostspawn exits. On Windows 11 26200 a running copy the user muted is what
    # Windows remembers for the app (committed ~5 s after the mute), so leaving it running would make the "after exit"
    # checks below test the user's own mute instead of ghostspawn's restore.
    Stop-Process -Id $late.Id -Force -ErrorAction SilentlyContinue
    $g.WaitForExit()
    $log6 = @(Get-Content "$tmp\6.txt")
    $log6 | Where-Object { $_ -match 'audio: (muted|unmuted|restored)' } | ForEach-Object { "  $_" }
    # Inside a packaged app's container it is the watchdog that clears the real entry.
    if (Test-Path $wdLog) { $log6 += @(Get-Content $wdLog) }
    Check (@($log6 | Where-Object { $_ -match "unmuted new session of pid $($late.Id) |cleared the mute Windows persisted for $AppRx" }).Count -gt 0) "concurrent: log shows the persisted/inherited mute was cleared (so the scenario really happened)"

    # 4d: after ghostspawn exits, a new outside copy is unmuted, at once and after the persistence delay
    $now = Normal-Run-Muted
    Check ($now.Count -gt 0 -and -not ($now -contains $true)) "after exit: outside copy started right away is unmuted ($($now -join ','))"
    Start-Sleep -Milliseconds $PersistMs
    $later = Normal-Run-Muted
    Check ($later.Count -gt 0 -and -not ($later -contains $true)) "after exit: outside copy started $($PersistMs / 1000) s later is unmuted ($($later -join ','))"
    Stop-Process -Id $outside.Id, $late.Id -Force -ErrorAction SilentlyContinue

    # 4c: outside copy the user had muted before ghostspawn started is left muted
    New-App 'user-muted'
    $own = Start-Outside 40; $null = Wait-Session $own.Id
    $null = [GhostSpawnTests.AudioSessions]::SetMute([uint32]$own.Id, $true)
    Start-Sleep -Milliseconds $PersistMs   # the user's mute is the persisted state now
    $g = Start-Ghost @('-v', '-t', '14') "$tmp\7.txt"; $child = ChildPid "$tmp\7.txt"
    $null = Wait-Session $child; Start-Sleep -Milliseconds 1500
    Check ((MuteOf $own.Id) -contains $true) "user-muted: outside pid $($own.Id) muted before ghostspawn stays muted ($((MuteOf $own.Id) -join ','))"
    $next = Start-Outside 20; $null = Wait-Session $next.Id; Start-Sleep -Milliseconds 1000
    Check ((MuteOf $next.Id) -contains $true) "user-muted: a new outside copy keeps the user's persisted mute ($((MuteOf $next.Id) -join ','))"
    $g.WaitForExit()
    Check ((MuteOf $own.Id) -contains $true) "user-muted: outside pid $($own.Id) still muted after ghostspawn exits"
    $log7 = @(Get-Content "$tmp\7.txt")
    Check (@($log7 | Where-Object { $_ -match 'unmuted' -and $_ -notmatch 'restored' }).Count -eq 0) "user-muted: ghostspawn unmuted nothing outside the job"
    Stop-Process -Id $own.Id, $next.Id -Force -ErrorAction SilentlyContinue
}

# --- 4e. restarts inside the window in which Windows has not applied the unmute yet ---------------------------------
# An unmute reaches new sessions of an app only when the audio service commits it, up to ~5 s later. A copy started before
# that still starts muted. It must not be mistaken for an app the user had muted (that made the mute permanent, up to
# 0.4.2), and the user's own copy must be unmuted at once, without ever touching a copy that runs under ghostspawn.
function Kill-Ghost($g, [string]$err) {
    # Force-stops a run as an agent's stop button does, once its app is muted and its watchdog is up; returns the watchdog.
    Wait-Log $err 'watchdog pid \d+ started'
    $l = Select-String -Path $err -Pattern 'watchdog pid (\d+) started' | Select-Object -First 1
    $wd = if ($l) { Get-Process -Id ([int]$l.Matches[0].Groups[1].Value) -ErrorAction SilentlyContinue }
    if ($wd) { $null = $wd.Handle }
    Stop-Process -Id $g.Id -Force
    $wd
}
function Check-Journal([string]$what) {
    $ok = try { $null = JournalApps; $true } catch { $false }
    $corrupt = @(Get-ChildItem (Split-Path $journal) -Filter 'audio-journal.corrupt-*' -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $script:began })
    Check ($ok -and $corrupt.Count -eq 0) "${what}: audio-journal.json is intact"
    Check (@(JournalApps | Where-Object { $_ -match $AppRx }).Count -eq 0) "${what}: no journal entry left for the app"
}
function Check-NormalLaunch([string]$what) {
    $m = Normal-Run-Muted
    Check ($m.Count -gt 0 -and -not ($m -contains $true)) "${what}: a normal launch afterwards starts unmuted ($($m -join ','))"
}
function Check-Unmuted([uint32]$procId, [string]$what) {
    # The helper unmutes the copy as its session appears; allow it 1.5 s on a loaded machine, and it must stay that way.
    $null = Wait-Session $procId; $sw = [Diagnostics.Stopwatch]::StartNew(); $m = MuteOf $procId; $first = $m -join ','
    while ($sw.ElapsedMilliseconds -lt 1500 -and ($m -contains $true)) { Start-Sleep -Milliseconds 25; $m = MuteOf $procId }
    $ms = $sw.ElapsedMilliseconds; Start-Sleep -Milliseconds 400; $m = MuteOf $procId
    Check ($m.Count -gt 0 -and -not ($m -contains $true)) "${what} (first seen muted=$first, unmuted after $ms ms, then $($m -join ','))"
}
$began = Get-Date

foreach ($cycles in 1, 3) {
    foreach ($end in 'clean', 'killed') {
        if (-not (Part "restart-kill-$cycles-$end")) { continue }
        New-App "rk$cycles$end"; $what = "force-stop x$cycles, restart after 1 s, last run $end"
        for ($c = 1; $c -le $cycles; $c++) {
            $err = "$tmp\rk-$cycles-$end-$c.txt"; $g = Start-Ghost @('-v', '-t', '40') $err @('40')
            $null = Wait-Muted (ChildPid $err); $wd = Kill-Ghost $g $err; Start-Sleep -Seconds 1
        }
        $err = "$tmp\rk-$cycles-$end-last.txt"; $g = Start-Ghost @('-v', '-t', $(if ($end -eq 'clean') { '3' } else { '40' })) $err @('40')
        $m = Wait-Muted (ChildPid $err)
        Check ($m.Count -gt 0 -and -not ($m -contains $false)) "${what}: the restarted app is muted ($($m -join ','))"
        if ($end -eq 'clean') { $g.WaitForExit() } else { $wd = Kill-Ghost $g $err; $null = $wd -and $wd.WaitForExit(20000) }
        Get-Content $err | Where-Object { $_ -match 'originally|committed|no commit|handed' } | ForEach-Object { "  $_" }
        Check (Select-String -Path $err -Pattern 'muted session of .* originally unmuted' -Quiet) "${what}: the leftover mute is recognised as ghostspawn's own"
        Check-NormalLaunch $what
        Check-Journal $what
    }
}

if (Part 'restart-clean') {
    # a. the next run starts 1 s after ghostspawn has exited
    New-App 'rc-after'; $what = 'clean exit, restart 1 s after ghostspawn exited'
    foreach ($c in 1, 2) { $g = Start-Ghost @('-v', '-t', '3') "$tmp\rc-a$c.txt"; $null = ChildPid "$tmp\rc-a$c.txt"; $g.WaitForExit(); if ($c -eq 1) { Start-Sleep -Seconds 1 } }
    Check (Select-String -Path "$tmp\rc-a2.txt" -Pattern 'muted session of .* originally unmuted' -Quiet) "${what}: the app counts as originally unmuted"
    Check-NormalLaunch $what; Check-Journal $what

    # b. the next run starts 1 s after the app ended, while the first ghostspawn still waits for Windows
    New-App 'rc-overlap'; $what = 'clean exit, restart 1 s after the app ended'
    $g1 = Start-Ghost @('-v', '-t', '30') "$tmp\rc-b1.txt" @('2'); $c1 = ChildPid "$tmp\rc-b1.txt"; $null = Wait-Muted $c1; Wait-Process -Id $c1 -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    Check (-not $g1.HasExited) "${what}: the first ghostspawn is still waiting for Windows to apply the unmute"
    $g2 = Start-Ghost @('-v', '-t', '8') "$tmp\rc-b2.txt"; $c2 = ChildPid "$tmp\rc-b2.txt"; $null = Wait-Muted $c2
    $g1.WaitForExit(); Start-Sleep -Milliseconds 300
    Check (-not ((MuteOf $c2) -contains $false) -and (MuteOf $c2).Count) "${what}: the second run is still muted once the first is done ($((MuteOf $c2) -join ','))"
    Check (@(JournalApps | Where-Object { $_ -match $AppRx }).Count -eq 1) "${what}: the second run's journal entry survives the first run's cleanup"
    $g2.WaitForExit()
    Check (Select-String -Path "$tmp\rc-b2.txt" -Pattern 'muted session of .* originally unmuted' -Quiet) "${what}: the app counts as originally unmuted"
    Check-NormalLaunch $what; Check-Journal $what

    # c. the user opens a copy of their own in that same moment
    New-App 'rc-outside'; $what = 'clean exit, own copy opened 1 s after the app ended'
    $g1 = Start-Ghost @('-v', '-t', '30') "$tmp\rc-c.txt" @('2'); $c1 = ChildPid "$tmp\rc-c.txt"; $null = Wait-Muted $c1; Wait-Process -Id $c1 -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1; $own = Start-Outside 10
    Check-Unmuted $own.Id "${what}: it is unmuted"
    $g1.WaitForExit(); Stop-Process -Id $own.Id -Force -ErrorAction SilentlyContinue
    Check-NormalLaunch $what; Check-Journal $what

    # d. ghostspawn is force-stopped while it waits, and the next run starts 1 s later
    New-App 'rc-killed'; $what = 'force-stopped during a clean exit, restart after 1 s'
    $g1 = Start-Ghost @('-v', '-t', '30') "$tmp\rc-d1.txt" @('2'); $c1 = ChildPid "$tmp\rc-d1.txt"; $null = Wait-Muted $c1; Wait-Process -Id $c1 -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 1200; Stop-Process -Id $g1.Id -Force; Start-Sleep -Seconds 1
    $g2 = Start-Ghost @('-v', '-t', '3') "$tmp\rc-d2.txt"; $null = ChildPid "$tmp\rc-d2.txt"; $g2.WaitForExit()
    Check (Select-String -Path "$tmp\rc-d2.txt" -Pattern 'muted session of .* originally unmuted' -Quiet) "${what}: the app counts as originally unmuted"
    Check-NormalLaunch $what; Check-Journal $what
}

if (Part 'restart-outside') {
    # a. only the helper of the killed run is left to unmute the user's copy
    New-App 'ro-alone'; $what = 'force-stop, own copy after 1 s'
    $err = "$tmp\ro-a.txt"; $g = Start-Ghost @('-v', '-t', '40') $err @('40'); $null = Wait-Muted (ChildPid $err); $wd = Kill-Ghost $g $err
    Start-Sleep -Seconds 1; $own = Start-Outside 14
    Check-Unmuted $own.Id "${what}: the helper unmutes it"
    $null = $wd.WaitForExit(20000)
    Check ($wd.HasExited) "${what}: the helper has exited"
    Check (-not ((MuteOf $own.Id) -contains $true)) "${what}: it is still unmuted after the helper has gone ($((MuteOf $own.Id) -join ','))"
    Stop-Process -Id $own.Id -Force -ErrorAction SilentlyContinue
    Check-NormalLaunch $what; Check-Journal $what

    # b. at the same moment the app is restarted through ghostspawn: that copy must stay muted all the time
    New-App 'ro-both'; $what = 'force-stop, own copy and new ghostspawn run after 1 s'
    $err = "$tmp\ro-b1.txt"; $g = Start-Ghost @('-v', '-t', '40') $err @('40'); $null = Wait-Muted (ChildPid $err); $wd = Kill-Ghost $g $err
    Start-Sleep -Seconds 1
    $own = Start-Outside 25; $g2 = Start-Ghost @('-v', '-t', '10') "$tmp\ro-b2.txt" @('40'); $hidden = ChildPid "$tmp\ro-b2.txt"
    $null = Wait-Muted $hidden; $leaks = 0; $samples = 0; $entryLost = 0; $ownMutedLate = 0; $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 7000) {   # past Windows' commit and the first helper's whole life
        $l = Sessions; $h = @($l | Where-Object { $_.Pid -eq $hidden }); if ($h.Count) { $samples++; if (@($h | Where-Object { -not $_.Muted }).Count) { $leaks++ } }
        if ($sw.ElapsedMilliseconds -gt 1500 -and @($l | Where-Object { $_.Pid -eq $own.Id -and $_.Muted }).Count) { $ownMutedLate++ }
        if (@(JournalApps | Where-Object { $_ -match $AppRx }).Count -eq 0) { $entryLost++ }
        Start-Sleep -Milliseconds 40
    }
    Check ($samples -gt 20 -and $leaks -eq 0) "${what}: the new run stays muted ($leaks of $samples samples unmuted)"
    Check ($ownMutedLate -eq 0 -and (MuteOf $own.Id).Count) "${what}: the own copy is unmuted ($ownMutedLate samples muted after 1.5 s)"
    Check ($entryLost -eq 0) "${what}: the new run's journal entry is never deleted by the old helper"
    Check ($wd.HasExited) "${what}: the old helper has exited"
    $g2.WaitForExit()
    Check (-not ((MuteOf $own.Id) -contains $true)) "${what}: the own copy is still unmuted after both runs ($((MuteOf $own.Id) -join ','))"
    Stop-Process -Id $own.Id -Force -ErrorAction SilentlyContinue
    Check-NormalLaunch $what; Check-Journal $what

    # c. the helper unmutes a copy once: a mute the user sets right after that is theirs
    New-App 'ro-user'; $what = 'force-stop, own copy muted by the user'
    $err = "$tmp\ro-c.txt"; $g = Start-Ghost @('-v', '-t', '40') $err @('40'); $null = Wait-Muted (ChildPid $err); $wd = Kill-Ghost $g $err
    Start-Sleep -Seconds 1; $own = Start-Outside 20; Check-Unmuted $own.Id "${what}: the helper unmutes it first"
    $null = [GhostSpawnTests.AudioSessions]::SetMute([uint32]$own.Id, $true); $null = $wd.WaitForExit(20000); Start-Sleep -Milliseconds 500
    Check ((MuteOf $own.Id) -contains $true) "${what}: the user's own mute is left alone ($((MuteOf $own.Id) -join ','))"
    Check-Journal $what   # nothing left behind that would make a later run undo the user's mute
    Stop-Process -Id $own.Id -Force -ErrorAction SilentlyContinue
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

}
finally {
    Remove-Apps   # the app copies, their processes and Windows' per-app audio entries for them
}
if ($failed) { "  logs of this run kept in $tmp" } else { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
exit $failed
