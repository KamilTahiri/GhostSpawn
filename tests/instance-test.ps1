# The already-running and likely-handoff warnings. Exit code = number of failed checks.
#  - A copy of a (non-shell) app runs outside ghostspawn: a run of the same exe warns "already-running" with that PID,
#    and GHOSTSPAWN_NO_INSTANCE_WARNING=1 silences it.
#  - likely-handoff: given only when the main process exits with 0 within 10 s and no window of the job appeared
#    (not for a run that showed a window, exited non-zero, or ran longer).
#  - Shells and runtimes (powershell.exe, cmd.exe) never warn, though copies of them always run.
#  - Two parallel ghostspawn runs of the same exe, nothing outside: neither warns about the other.
# Every app here is a test probe without a window on the visible desktop; the outside copies are console processes
# started hidden.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe"
)
$ErrorActionPreference = 'Continue'
$env:GHOSTSPAWN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)
$Exe = (Resolve-Path $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-instance-$PID"
New-Item -ItemType Directory -Force $work | Out-Null
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }

$probe = Join-Path $work "InstanceProbe_$([guid]::NewGuid().ToString('N')).exe"
Add-Type -Path "$PSScriptRoot\fixtures\InstanceProbe.cs" -OutputAssembly $probe -OutputType ConsoleApplication `
    -ReferencedAssemblies System.Windows.Forms
$probeRx = [regex]::Escape($probe)

$n = 0
# Runs ghostspawn to the end; returns its exit code and stderr lines.
function Invoke-Ghost([string[]]$ghostArgs, [string[]]$command) {
    $script:n++
    $err = Join-Path $work "run$script:n.txt"
    $p = Start-Process $Exe -ArgumentList ($ghostArgs + @('--') + $command) -NoNewWindow -PassThru -Wait `
        -RedirectStandardError $err -RedirectStandardOutput "$err.out"
    [pscustomobject]@{ Code = $p.ExitCode; Err = @(Get-Content $err -ErrorAction SilentlyContinue) }
}
function Warned($run, [string]$kind) { @($run.Err | Where-Object { $_ -match "^ghostspawn: warning: $kind " }) }
function Start-Hidden([string]$file, [string[]]$arguments) {
    Start-Process $file -ArgumentList $arguments -WindowStyle Hidden -PassThru
}

try {
    # --- A copy outside ghostspawn ----------------------------------------------------------------------------------
    $outside = Start-Hidden $probe @('sleep', '120')
    Start-Sleep -Milliseconds 500

    $r = Invoke-Ghost @('-t', '20') @("`"$probe`"", 'sleep', '2')
    $w = @(Warned $r 'already-running')
    $w | ForEach-Object { "  $_" }
    Check ($w.Count -eq 1 -and $w[0] -match "exe=`"$probeRx`" pids=$($outside.Id) hint=`"") "outside copy: one already-running line naming the exe and pid $($outside.Id)"
    Check ($r.Code -eq 0) "outside copy: the command's exit code 0 is passed through (got $($r.Code))"
    $h = @(Warned $r 'likely-handoff')
    $h | ForEach-Object { "  $_" }
    Check ($h.Count -eq 1 -and $h[0] -match "exe=`"$probeRx`" exit=0 elapsed=\d+\.\ds hint=`"") "quick exit 0 without a window: likely-handoff"
    Check (@($r.Err | Where-Object { $_ -match 'unmuted|outside the job' }).Count -eq 0) "warnings do not match patterns other tests assert on ('unmuted', 'outside the job')"

    $r = Invoke-Ghost @('-t', '20') @("`"$probe`"", 'window', '2')
    Check ((Warned $r 'already-running').Count -eq 1) "window run: already-running"
    Check ((Warned $r 'likely-handoff').Count -eq 0) "window run: a window appeared on the hidden desktop, so no likely-handoff"

    $r = Invoke-Ghost @('-t', '20') @("`"$probe`"", 'sleep', '1', '3')
    Check ((Warned $r 'likely-handoff').Count -eq 0 -and $r.Code -eq 3) "exit 3: no likely-handoff (exit code $($r.Code))"

    $r = Invoke-Ghost @('-t', '20') @("`"$probe`"", 'sleep', '11')
    Check ((Warned $r 'likely-handoff').Count -eq 0) "exit 0 after 11 s: no likely-handoff (outside the 10 s window)"

    $r = Invoke-Ghost @('-t', '3') @("`"$probe`"", 'sleep', '10')
    Check ((Warned $r 'already-running').Count -eq 1 -and (Warned $r 'likely-handoff').Count -eq 0 -and $r.Code -eq 124) "timeout: no likely-handoff (exit code $($r.Code))"

    $env:GHOSTSPAWN_NO_INSTANCE_WARNING = '1'
    try { $r = Invoke-Ghost @('-t', '20') @("`"$probe`"", 'sleep', '1') }
    finally { Remove-Item Env:\GHOSTSPAWN_NO_INSTANCE_WARNING }
    Check (@($r.Err | Where-Object { $_ -match '^ghostspawn: warning:' }).Count -eq 0) "GHOSTSPAWN_NO_INSTANCE_WARNING=1: no warning"

    $r = Invoke-Ghost @('-v', '-t', '20') @("`"$probe`"", 'sleep', '1')
    Check ((Warned $r 'already-running').Count -eq 1) "-v: the warning is still a plain 'ghostspawn: warning:' line"

    Stop-Process -Id $outside.Id -Force -ErrorAction SilentlyContinue
    $outside.WaitForExit(5000) | Out-Null
    $r = Invoke-Ghost @('-t', '20') @("`"$probe`"", 'sleep', '1')
    Check (@($r.Err | Where-Object { $_ -match '^ghostspawn: warning:' }).Count -eq 0) "no copy outside: no warning"

    # --- Shells and runtimes are skipped ----------------------------------------------------------------------------
    $ps = (Get-Command powershell.exe).Source
    $cmd = Join-Path $env:SystemRoot 'System32\cmd.exe'
    $psOutside = Start-Hidden $ps @('-NoProfile', '-Command', 'Start-Sleep 60')
    $cmdOutside = Start-Hidden $cmd @('/c', 'ping -n 60 127.0.0.1 >nul')
    Start-Sleep -Milliseconds 500
    $r = Invoke-Ghost @('-t', '20') @("`"$ps`"", '-NoProfile', '-Command', 'exit 0')
    Check (@($r.Err | Where-Object { $_ -match '^ghostspawn: warning:' }).Count -eq 0 -and $r.Code -eq 0) "powershell.exe (a copy runs outside): no warning"
    $r = Invoke-Ghost @('-t', '20') @("`"$cmd`"", '/c', 'exit 0')
    Check (@($r.Err | Where-Object { $_ -match '^ghostspawn: warning:' }).Count -eq 0 -and $r.Code -eq 0) "cmd.exe (a copy runs outside): no warning"
    Stop-Process -Id $psOutside.Id, $cmdOutside.Id -Force -ErrorAction SilentlyContinue

    # --- Parallel runs of the same exe, nothing outside ---------------------------------------------------------------
    $errA = Join-Path $work 'parallelA.txt'; $errB = Join-Path $work 'parallelB.txt'
    $a = Start-Process $Exe -ArgumentList @('-v', '-t', '20', '--', "`"$probe`"", 'sleep', '6') -NoNewWindow -PassThru `
        -RedirectStandardError $errA -RedirectStandardOutput "$errA.out"
    for ($i = 0; $i -lt 50 -and -not (Select-String -Path $errA -Pattern 'ResumeThread ok' -Quiet -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
    $b = Start-Process $Exe -ArgumentList @('-t', '20', '--', "`"$probe`"", 'sleep', '2') -NoNewWindow -PassThru `
        -RedirectStandardError $errB -RedirectStandardOutput "$errB.out"
    $a.WaitForExit(); $b.WaitForExit()
    $all = @(Get-Content $errA, $errB -ErrorAction SilentlyContinue | Where-Object { $_ -match '^ghostspawn: warning:' })
    $all | ForEach-Object { "  $_" }
    Check ($all.Count -eq 0) "parallel runs of the same exe: neither warns about the other"
}
finally {
    Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($work, [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
}
if ($failed) { "  logs kept in $work" } else { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
"$failed check(s) failed"
exit $failed
