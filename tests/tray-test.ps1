# The on-demand tray helper (ghostspawn --tray) and the per-run stop event. Exit code = number of failed checks.
#  1. Three parallel runs start exactly one helper; it sees all three and exits soon after the last run ends.
#  2. Back-to-back runs (the next starts right after the previous ends, within the 3 s grace) share one helper.
#  3. Setting a run's stop event (what the tray menu's Stop does) ends the wrapped app, and the run cleans up fully:
#     exit code 130, no process left, audio journal clean, the app starts unmuted afterwards, WPF switch restored,
#     no watchdog left.
#  4. --no-tray and GHOSTSPAWN_NO_TRAY=1 start no helper.
#  5. A helper that cannot start (bad desktop) neither fails nor delays the run.
#  6. The flyout (hidden desktop only; tests\fixtures\TrayMenuProbe.cs posts the helper the events Explorer sends,
#     clicks the flyout's parts at the points it reports, and reads what it shows from its window text): one row per
#     run with a live elapsed time and the audio state, Stop all only with 2+ runs; a click within the double-click time
#     after opening does nothing; the time ticks while open; the name and icon are inert; Esc, a click on the icon and
#     deactivation (a click outside) close it, and neither the closing click's button-up nor a double-click reopens it;
#     a row's Stop stops exactly that run (130) while the flyout stays open and shrinks; its speaker toggles the run's
#     real audio session off and on (the run does it, through its own events) with nothing left over after the run;
#     Stop all stops every run.
# Isolation: GHOSTSPAWN_HOME is a temp folder, so this test has its own registry, journals and tray mutex, and never
# meets a helper of the user's own runs. By default every helper starts on a hidden desktop that this test holds
# (GHOSTSPAWN_TRAY_DESKTOP), where Windows has no notification area: no icon ever reaches your taskbar. -Visible runs
# the helpers on your real desktop instead and also checks that the icon was added (it appears for a few seconds).
param(
    [string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe",
    [switch]$Visible
)
$ErrorActionPreference = 'Continue'
Remove-Item Env:\GHOSTSPAWN_NO_TRAY -ErrorAction SilentlyContinue
$Exe = (Resolve-Path $Exe).Path
Add-Type -Path "$PSScriptRoot\AudioSessions.cs"
$work = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-tray-$PID"
$home_ = Join-Path $work 'home'
New-Item -ItemType Directory -Force $home_ | Out-Null
$env:GHOSTSPAWN_HOME = $home_
$trayLog = Join-Path $home_ 'tray.log'
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }

# Test apps: a windowless sleeper, and a silent audio player (own exe name: Windows remembers mute per exe path).
$probe = Join-Path $work "TrayProbe_$([guid]::NewGuid().ToString('N')).exe"
Add-Type -Path "$PSScriptRoot\fixtures\InstanceProbe.cs" -OutputAssembly $probe -OutputType ConsoleApplication -ReferencedAssemblies System.Windows.Forms
$player = Join-Path $work "TrayStop_$([guid]::NewGuid().ToString('N')).exe"
Add-Type -Path "$PSScriptRoot\fixtures\SilencePlayer.cs" -OutputAssembly $player -OutputType ConsoleApplication
$probeB = Join-Path $work "TrayProbeB_$([guid]::NewGuid().ToString('N')).exe"
Copy-Item $probe $probeB
$menuProbe = Join-Path $work "TrayMenuProbe_$PID.exe"
Add-Type -Path "$PSScriptRoot\fixtures\TrayMenuProbe.cs" -OutputAssembly $menuProbe -OutputType ConsoleApplication

function TrayPids { @(Get-CimInstance Win32_Process -Filter "Name='ghostspawn.exe'" | Where-Object { $_.CommandLine -match '--tray"?\s*$' } | ForEach-Object { [int]$_.ProcessId }) }
$userTrays = TrayPids   # a helper of the user's own runs (other registry): never counted
function OurTrays { @(TrayPids | Where-Object { $userTrays -notcontains $_ }) }
function LogLines { if (Test-Path $trayLog) { @(Get-Content $trayLog) } else { @() } }
function Wait-Until([scriptblock]$cond, [int]$ms) { $sw = [Diagnostics.Stopwatch]::StartNew(); while (-not (& $cond) -and $sw.ElapsedMilliseconds -lt $ms) { Start-Sleep -Milliseconds 100 }; & $cond }
$n = 0
function Start-Ghost([string[]]$ghostArgs, [string[]]$command) {
    $script:n++
    $err = Join-Path $work "run$script:n.txt"
    $p = Start-Process $Exe -ArgumentList ($ghostArgs + @('--') + $command) -NoNewWindow -PassThru -RedirectStandardError $err -RedirectStandardOutput "$err.out"
    $null = $p.Handle
    [pscustomobject]@{ Proc = $p; Err = $err }
}

# The hidden desktop the helpers run on (held by a ghostspawn of its own, which never starts a helper).
$holder = $null
if (-not $Visible) {
    $desk = "GhostSpawnTrayTest_$PID"
    $holder = Start-Ghost @('--no-tray', '-d', $desk, '-t', '600') @("`"$probe`"", 'sleep', '600')
    $env:GHOSTSPAWN_TRAY_DESKTOP = "WinSta0\$desk"
    Start-Sleep -Milliseconds 800
}
"tray helpers run on: $(if ($Visible) { 'the visible desktop' } else { $env:GHOSTSPAWN_TRAY_DESKTOP })"

try {
    # --- 1. one helper for parallel runs --------------------------------------------------------------------------------
    $runs = foreach ($s in 4, 6, 8) { Start-Ghost @('-t', '30') @("`"$probe`"", 'sleep', "$s") }
    $seen3 = Wait-Until { @(LogLines | Where-Object { $_ -match '\] 3 active run\(s\)' }).Count -gt 0 } 6000
    $trays = OurTrays
    Check ($trays.Count -eq 1) "parallel: exactly one tray helper for 3 runs (pids: $($trays -join ','))"
    Check $seen3 "parallel: the helper lists all 3 runs"
    if ($Visible) { Check (@(LogLines | Where-Object { $_ -match 'icon added: GhostSpawn' }).Count -gt 0) "visible: the icon was added to the notification area" }
    $runs | ForEach-Object { $_.Proc.WaitForExit() }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $gone = Wait-Until { (OurTrays).Count -eq 0 } 9000
    Check $gone "parallel: the helper exited $($sw.ElapsedMilliseconds) ms after the last run (grace 3 s)"
    Check (@(LogLines | Where-Object { $_ -match 'no active run' }).Count -eq 1) "parallel: it logged leaving with no active run"
    Check (@($runs | Where-Object { $_.Proc.ExitCode -ne 0 }).Count -eq 0) "parallel: every run exited 0 ($(($runs | ForEach-Object { $_.Proc.ExitCode }) -join ','))"

    # --- 2. back-to-back runs share the helper ---------------------------------------------------------------------------
    $before = @(LogLines | Where-Object { $_ -match '\] started \(mutex' }).Count
    $a = Start-Ghost @('-t', '20') @("`"$probe`"", 'sleep', '2'); $a.Proc.WaitForExit()
    $b = Start-Ghost @('-t', '20') @("`"$probe`"", 'sleep', '2'); $b.Proc.WaitForExit()
    $null = Wait-Until { (OurTrays).Count -eq 0 } 9000
    $started = @(LogLines | Where-Object { $_ -match '\] started \(mutex' }).Count - $before
    Check ($started -eq 1) "back-to-back: one helper served both runs ($started started)"

    # --- 3. the stop event ends the run with a full cleanup ---------------------------------------------------------------
    $wpfKey = 'HKCU:\Software\Microsoft\Avalon.Graphics'
    $wpfBefore = (Get-ItemProperty $wpfKey -ErrorAction SilentlyContinue).DisableHWAcceleration
    $shot = Join-Path $work 'stop.png'
    $r = Start-Ghost @('-v', '-s', "`"$shot`"", '-t', '90') @("`"$player`"", '90')
    $muted = Wait-Until { Select-String -Path $r.Err -Pattern 'audio: muted session of pid (\d+)' -Quiet -ErrorAction SilentlyContinue } 15000
    $child = [int](Select-String -Path $r.Err -Pattern 'CreateProcessW -> pid (\d+)' | Select-Object -First 1).Matches[0].Groups[1].Value
    Check $muted "stop: the wrapped app (pid $child) was muted before the stop"
    Check ((Get-ItemProperty $wpfKey -ErrorAction SilentlyContinue).DisableHWAcceleration -eq 1) "stop: the WPF switch was on during the -s run"
    $entry = Get-ChildItem (Join-Path $home_ 'runs') -Filter "$($r.Proc.Id).*.job" | Select-Object -First 1
    $start = $entry.BaseName.Split('.')[1]
    $ev = $null
    $opened = [Threading.EventWaitHandle]::TryOpenExisting("Local\GhostSpawn.Stop.$($r.Proc.Id).$start", [ref]$ev)
    Check $opened "stop: the run's stop event exists (Local\GhostSpawn.Stop.$($r.Proc.Id).$start)"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    if ($opened) { $null = $ev.Set(); $ev.Dispose() }
    $exited = $r.Proc.WaitForExit(20000)
    Check ($exited -and $r.Proc.ExitCode -eq 130) "stop: ghostspawn exited by itself with 130 after $($sw.ElapsedMilliseconds) ms (got $(if ($exited) { $r.Proc.ExitCode } else { 'still running' }))"
    Check (@(Get-Content $r.Err | Where-Object { $_ -match '^ghostspawn: stop requested from the tray icon' }).Count -eq 1) "stop: stderr says the tray asked it to stop"
    Check (@(Get-Content $r.Err | Where-Object { $_ -match 'audio: restored original mute state' }).Count -eq 1) "stop: the normal audio restore ran"
    Check (-not (Get-Process -Id $child -ErrorAction SilentlyContinue)) "stop: the wrapped app pid $child is gone"
    Check (@(Get-Process | Where-Object { $_.Path -eq $player }).Count -eq 0) "stop: no process of the app left"
    $journal = Join-Path $home_ 'audio-journal.json'
    # Apps ghostspawn still has to unmute ("released" lists apps that are done).
    function InJournal([string]$leaf) { if (Test-Path $journal) { $j = Get-Content $journal -Raw | ConvertFrom-Json; @(@($j.apps) + @($j.entries | ForEach-Object { $_.app }) | Where-Object { $_ -match [regex]::Escape($leaf) }).Count -gt 0 } else { $false } }
    Check (-not (InJournal (Split-Path $player -Leaf))) "stop: no audio journal entry left for the app"
    Check ((Get-ItemProperty $wpfKey -ErrorAction SilentlyContinue).DisableHWAcceleration -eq $wpfBefore -and -not (Test-Path (Join-Path $home_ 'wpf-render.json'))) "stop: WPF switch restored ('$((Get-ItemProperty $wpfKey -ErrorAction SilentlyContinue).DisableHWAcceleration)', was '$wpfBefore')"
    $wd = Wait-Until { @(Get-CimInstance Win32_Process -Filter "Name='ghostspawn.exe'" | Where-Object { $_.CommandLine -match "--watchdog $($r.Proc.Id) " }).Count -eq 0 } 10000
    Check $wd "stop: the run's watchdog has exited"
    Check (-not (Test-Path $entry.FullName) -and -not (Test-Path ([IO.Path]::ChangeExtension($entry.FullName, '.info')))) "stop: the run's registry entry is gone"
    $copy = Start-Process $player -ArgumentList '8' -WindowStyle Hidden -PassThru
    $m = @(); for ($i = 0; $i -lt 100 -and $m.Count -eq 0 -and -not $copy.HasExited; $i++) { $m = @([GhostSpawnTests.AudioSessions]::List() | Where-Object { $_.Pid -eq $copy.Id } | ForEach-Object { $_.Muted }); if ($m.Count -eq 0) { Start-Sleep -Milliseconds 100 } }
    Stop-Process -Id $copy.Id -Force -ErrorAction SilentlyContinue
    Check ($m.Count -gt 0 -and -not ($m -contains $true)) "stop: a copy of the app started afterwards is not muted ($($m -join ','))"
    $null = Wait-Until { (OurTrays).Count -eq 0 } 9000

    # --- 4. suppression ------------------------------------------------------------------------------------------------
    $before = @(LogLines | Where-Object { $_ -match '\] started \(mutex' }).Count
    $r = Start-Ghost @('--no-tray', '-t', '20') @("`"$probe`"", 'sleep', '3')
    $any = $false; while (-not $r.Proc.HasExited) { if ((OurTrays).Count -gt 0) { $any = $true }; Start-Sleep -Milliseconds 100 }
    Check (-not $any -and $r.Proc.ExitCode -eq 0) "--no-tray: no helper during the run (exit $($r.Proc.ExitCode))"
    $env:GHOSTSPAWN_NO_TRAY = '1'
    try {
        $r = Start-Ghost @('-t', '20') @("`"$probe`"", 'sleep', '3')
        $any = $false; while (-not $r.Proc.HasExited) { if ((OurTrays).Count -gt 0) { $any = $true }; Start-Sleep -Milliseconds 100 }
    }
    finally { Remove-Item Env:\GHOSTSPAWN_NO_TRAY }
    Check (-not $any -and $r.Proc.ExitCode -eq 0) "GHOSTSPAWN_NO_TRAY=1: no helper during the run (exit $($r.Proc.ExitCode))"
    Check ((@(LogLines | Where-Object { $_ -match '\] started \(mutex' }).Count - $before) -eq 0) "suppressed runs: no helper started at all"

    # --- 5. a helper that cannot start never breaks the run --------------------------------------------------------------
    $saved = $env:GHOSTSPAWN_TRAY_DESKTOP
    $env:GHOSTSPAWN_TRAY_DESKTOP = "WinSta0\NoSuchDesktop_$PID"
    try {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $r = Start-Ghost @('-v', '-t', '20') @("`"$probe`"", 'sleep', '1'); $r.Proc.WaitForExit()
        $ms = $sw.ElapsedMilliseconds
    }
    finally { if ($saved) { $env:GHOSTSPAWN_TRAY_DESKTOP = $saved } else { Remove-Item Env:\GHOSTSPAWN_TRAY_DESKTOP } }
    $note = @(Get-Content $r.Err | Where-Object { $_ -match 'tray: ' })
    $note | ForEach-Object { "  $_" }
    Check ($r.Proc.ExitCode -eq 0 -and $ms -lt 5000) "bad tray desktop: the run still exits 0, in $ms ms"
    Check (@($note | Where-Object { $_ -match 'tray: (could not start the helper|helper pid \d+ started)' }).Count -eq 1) "bad tray desktop: the attempt is only logged under -v"
    $null = Wait-Until { (OurTrays).Count -eq 0 } 8000

    # --- 6. the flyout ------------------------------------------------------------------------------------------------
    if ($Visible) { "SKIP flyout: it would open on your screen (run without -Visible)" }
    else {
        function Probe-Flyout([string]$scenario, [string[]]$probeArgs) {
            Start-Sleep -Milliseconds 1000   # past the reopen guard: a click right after the last close is (rightly) ignored
            $m = Start-Ghost @('--no-tray', '-d', $desk, '-t', '90') (@("`"$menuProbe`"", $scenario) + $probeArgs)
            $m.Proc.WaitForExit()
            $out = @(Get-Content "$($m.Err).out" -Encoding UTF8)
            foreach ($line in $out) {
                if ($line -match '^CHECK (\d) (.*)$') { Check ($Matches[1] -eq '1') "flyout ($scenario): $($Matches[2])" | Out-Host }
                elseif ($line -match '^FLYOUT (.*)$') { "  | $($Matches[1])" | Out-Host }
            }
            Check ($m.Proc.ExitCode -eq 0) "flyout ($scenario): the probe finished (exit $($m.Proc.ExitCode))" | Out-Host
            $out   # for the caller (AUDIO / STOPPED lines); the checks above went to the screen
        }
        function Stop-Run($run) {
            $e = Get-ChildItem (Join-Path $home_ 'runs') -Filter "$($run.Proc.Id).*.job" | Select-Object -First 1
            $h = $null
            if ($e -and [Threading.EventWaitHandle]::TryOpenExisting("Local\GhostSpawn.Stop.$($run.Proc.Id).$($e.BaseName.Split('.')[1])", [ref]$h)) { $null = $h.Set(); $h.Dispose() }
        }
        $logBefore = (LogLines).Count
        function NewLog { @(LogLines | Select-Object -Skip $logBefore) }
        $leafA = Split-Path $probe -Leaf; $leafB = Split-Path $probeB -Leaf

        # 6a. two runs: layout, guards, live timer, dismissal, and Stop of exactly one run
        $ra = Start-Ghost @('-t', '120') @("`"$probe`"", 'sleep', '110')
        $rb = Start-Ghost @('-t', '120') @("`"$probeB`"", 'sleep', '110')
        $two = Wait-Until { @(NewLog | Where-Object { $_ -match '\] 2 active run\(s\)' }).Count -gt 0 } 10000
        Check $two "flyout: the helper lists both runs"
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $null = Probe-Flyout 'two' @($leafA, $leafB)
        $bExited = $rb.Proc.WaitForExit(20000)
        Check ($bExited -and $rb.Proc.ExitCode -eq 130) "flyout: Stop on $leafB's row ended that run with 130 (got $(if ($bExited) { $rb.Proc.ExitCode } else { 'still running' }))"
        Check (-not $ra.Proc.HasExited) "flyout: the other run ($leafA) keeps running"
        $stops = @(NewLog | Where-Object { $_ -match 'stop requested for pid' })
        Check ($stops.Count -eq 1 -and $stops[0] -match [regex]::Escape($leafB)) "flyout: exactly one stop was requested, for $leafB ($($stops.Count))"
        Check (@(NewLog | Where-Object { $_ -match 'flyout: Stop clicked right after opening: ignored' }).Count -ge 1) "flyout: the helper logged ignoring the Stop clicked right after opening"
        Check (@(NewLog | Where-Object { $_ -match "flyout: click on $([regex]::Escape($leafA))'s (name|icon): nothing to do" }).Count -eq 2) "flyout: the clicks on the name and icon did nothing"
        Check (@(NewLog | Where-Object { $_ -match 'right after the flyout closed: ignored' }).Count -ge 1) "flyout: the helper logged ignoring the icon clicks right after it closed"
        foreach ($why in 'Esc', 'tray icon clicked', 'clicked outside') {
            Check (@(NewLog | Where-Object { $_ -match "flyout: closed \($why\)" }).Count -ge 1) "flyout: closed by '$why'"
        }
        $null = Probe-Flyout 'one' @($leafA)
        Check (-not $ra.Proc.HasExited) "flyout: opening and dismissing it stopped nothing"

        # 6b. the speaker toggles the run's real audio: unmute, then mute again, through the flyout
        $rp = Start-Ghost @('-v', '-t', '120') @("`"$player`"", '110')
        $muted = Wait-Until { Select-String -Path $rp.Err -Pattern 'audio: muted session of pid (\d+)' -Quiet -ErrorAction SilentlyContinue } 15000
        $pchild = [int](Select-String -Path $rp.Err -Pattern 'CreateProcessW -> pid (\d+)' | Select-Object -First 1).Matches[0].Groups[1].Value
        function PlayerMute { @([GhostSpawnTests.AudioSessions]::List() | Where-Object { $_.Pid -eq $pchild } | ForEach-Object { $_.Muted }) }
        Check ($muted -and (PlayerMute) -contains $true) "flyout audio: the wrapped player (pid $pchild) starts muted ($((PlayerMute) -join ','))"
        $leafP = Split-Path $player -Leaf
        $out = Probe-Flyout 'mute' @($leafP)
        $unmuted = Wait-Until { $m = PlayerMute; $m.Count -gt 0 -and -not ($m -contains $true) } 3000
        Check (($out -match '^AUDIO muted -> unmuted').Count -eq 1 -and $unmuted) "flyout audio: the speaker unmuted the real session ($((PlayerMute) -join ','))"
        $out = Probe-Flyout 'mute' @($leafP)
        $remuted = Wait-Until { $m = PlayerMute; $m.Count -gt 0 -and -not ($m -contains $false) } 3000
        Check (($out -match '^AUDIO unmuted -> muted').Count -eq 1 -and $remuted) "flyout audio: the speaker muted it again ($((PlayerMute) -join ','))"
        Check (@(Get-Content $rp.Err | Where-Object { $_ -match '^ghostspawn: audio (un)?muted from the tray icon' }).Count -eq 2) "flyout audio: the run itself did both changes (its stderr)"
        $null = Probe-Flyout 'mute' @($leafP)   # unmuted when it ends: the restore must still leave nothing behind
        $null = Wait-Until { $m = PlayerMute; $m.Count -gt 0 -and -not ($m -contains $true) } 3000
        Stop-Run $rp
        $pExited = $rp.Proc.WaitForExit(20000)
        Check ($pExited -and $rp.Proc.ExitCode -eq 130) "flyout audio: the run stops cleanly (exit $(if ($pExited) { $rp.Proc.ExitCode } else { 'still running' }))"
        Check (-not (InJournal $leafP)) "flyout audio: no journal entry left after toggling"
        $copy = Start-Process $player -ArgumentList '8' -WindowStyle Hidden -PassThru
        $m = @(); for ($i = 0; $i -lt 100 -and $m.Count -eq 0 -and -not $copy.HasExited; $i++) { $m = @([GhostSpawnTests.AudioSessions]::List() | Where-Object { $_.Pid -eq $copy.Id } | ForEach-Object { $_.Muted }); if ($m.Count -eq 0) { Start-Sleep -Milliseconds 100 } }
        Stop-Process -Id $copy.Id -Force -ErrorAction SilentlyContinue
        Check ($m.Count -gt 0 -and -not ($m -contains $true)) "flyout audio: a copy of the player started afterwards is not muted ($($m -join ','))"

        # 6c. Stop all
        $rc = Start-Ghost @('-t', '120') @("`"$probeB`"", 'sleep', '110')
        $three = Wait-Until { @(NewLog | Where-Object { $_ -match '\] 2 active run\(s\)' }).Count -ge 2 } 10000
        $null = Probe-Flyout 'stopall' @()
        $aDone = $ra.Proc.WaitForExit(20000); $cDone = $rc.Proc.WaitForExit(20000)
        Check ($aDone -and $cDone -and $ra.Proc.ExitCode -eq 130 -and $rc.Proc.ExitCode -eq 130) "flyout: 'Stop all' ended both runs with 130 ($($ra.Proc.ExitCode), $($rc.Proc.ExitCode))"
        Check (@(NewLog | Where-Object { $_ -match 'flyout: Stop all 2 runs' }).Count -eq 1) "flyout: the helper logged 'Stop all 2 runs'"
        $null = Wait-Until { (OurTrays).Count -eq 0 } 9000
        Check ((OurTrays).Count -eq 0) "flyout: the helper exited after the last run"
        Check (@(NewLog | Where-Object { $_ -match 'glyph \d+x\d+ at \d+ dpi for a (light|dark) taskbar' }).Count -ge 1) "flyout: the helper drew its glyph at the small-icon size for the taskbar theme"
    }
}
finally {
    if ($holder) { Stop-Process -Id $holder.Proc.Id -Force -ErrorAction SilentlyContinue }
    OurTrays | ForEach-Object { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue }
    Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($work, [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue
    Remove-Item Env:\GHOSTSPAWN_HOME, Env:\GHOSTSPAWN_TRAY_DESKTOP -ErrorAction SilentlyContinue
    # Windows' remembered audio entries for the test player.
    $store = 'HKCU:\SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore'
    $rx = [regex]::Escape((Split-Path $player -Leaf))
    Get-ChildItem $store -ErrorAction SilentlyContinue | Where-Object { "$((Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).'(default)')" -match $rx } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
}
if ($failed) { "  logs kept in $work"; LogLines | Select-Object -Last 30 | ForEach-Object { "  tray.log: $_" } }
else { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
"$failed check(s) failed"
exit $failed
