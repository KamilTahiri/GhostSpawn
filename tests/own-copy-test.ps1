# Your own copy of an app must start with sound, whatever a hidden run of the same exe is doing. Exit code = failed checks.
#
# Every case runs a small silent test app (tests\fixtures\DevicePlayer.cs) under ghostspawn, then starts the same exe normally
# and reads the mute state that copy's audio sessions start with. Each case uses its own copy of the exe, because Windows
# remembers the mute per executable path AND per playback device: with two active devices every case checks both.
#   while          the copy is opened while the hidden, muted run is active
#   while-stalled  the same while ghostspawn itself is frozen, so nothing can unmute the copy after it has started
#   reopen         a copy that was open before the run closes its audio session and opens a new one during it
#   killed         ghostspawn is force-killed long after it muted the app; the copy is opened once its watchdog has finished
#   killed-early   the same, but killed before the watchdog was ready (the watchdog is frozen as it starts, until the kill is over)
#   killed-gap     the copy is opened right after such a kill, before the watchdog has done anything
#   device-switch  the hidden app moves from one device to the other, then the run ends normally
#
# Inside a packaged (MSIX) app, such as an agent's shell in the Claude desktop app, ghostspawn only sees a private copy of the
# registry key that holds the mute. So by default each case runs twice: from this shell, and outside any container (started
# under Explorer, without a window). The cases run in parallel, a few at a time: about 1.5 minutes in all.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe",
    [string]$Only = 'while,while-stalled,reopen,killed,killed-early,killed-gap,device-switch',
    [ValidateSet('both', 'here', 'outside')][string]$Side = 'both',
    [int]$Parallel = 6,
    [string]$Case, [string]$Work, [string]$Out, [switch]$Cleanup   # internal: one case in a process of its own; the cleanup
)
$ErrorActionPreference = 'Continue'
$env:GHOSTSPAWN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)
Add-Type -Path "$PSScriptRoot\OutsideContainer.cs"
$store = 'HKCU:\SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore'

if ($Cleanup) {   # Windows' audio entries for the test apps, as this side of the container sees them
    $rx = [regex]::Escape((Split-Path $Work -Leaf))
    Get-ChildItem $store -ErrorAction SilentlyContinue | Where-Object { "$((Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).'(default)')" -match $rx } |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    if ($Out) { Set-Content $Out 'done' }
    exit 0
}

if (-not $Case) {
    $Exe = (Resolve-Path $Exe).Path
    $Work = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-own-copy-$PID"; New-Item -ItemType Directory -Force $Work | Out-Null
    Add-Type -Path "$PSScriptRoot\fixtures\DevicePlayer.cs" -OutputAssembly "$Work\DevicePlayer.exe" -OutputType ConsoleApplication
    $inside = [GhostSpawnTests.OutsideContainer]::CallerIsInside()
    "this shell runs in a packaged app's container: $inside; active playback devices: $(@(& "$Work\DevicePlayer.exe" --devices).Count)"
    $ps = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
    $base = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Exe `"$Exe`" -Work `"$Work`""
    $sides = if ($Side -eq 'both') { 'here', 'outside' } else { , $Side }
    $todo = [Collections.Generic.Queue[object]]::new(); $running = @{}; $failed = 0
    foreach ($c in ($Only -split '[,\s]+' | Where-Object { $_ })) { foreach ($s in $sides) { $todo.Enqueue(@($c, $s)) } }
    while ($todo.Count -or $running.Count) {
        while ($todo.Count -and $running.Count -lt $Parallel) {
            $c, $s = $todo.Dequeue(); $file = "$Work\result-$s-$c.txt"; $cmd = "$base -Side $s -Case $c -Out `"$file`""
            $id = if ($s -eq 'outside') { [GhostSpawnTests.OutsideContainer]::Start("`"$ps`" $cmd") } else { (Start-Process $ps -ArgumentList $cmd -WindowStyle Hidden -PassThru).Id }
            $running[$file] = @($id, [Diagnostics.Stopwatch]::StartNew(), "$s $c")
        }
        Start-Sleep -Milliseconds 250
        foreach ($file in @($running.Keys)) {
            $id, $sw, $name = $running[$file]
            if (Get-Process -Id $id -ErrorAction SilentlyContinue) { if ($sw.Elapsed.TotalSeconds -lt 90) { continue }; Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
            $running.Remove($file)
            $lines = @(Get-Content $file -ErrorAction SilentlyContinue)
            if (-not ($lines -match '^(PASS|FAIL) ')) { $lines += "FAIL ${name}: the case did not finish" }
            $lines; $failed += @($lines -match '^FAIL ').Count
        }
    }
    Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($Work, [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue
    $null = [GhostSpawnTests.OutsideContainer]::Start("`"$ps`" $base -Cleanup -Out `"$Work\cleaned.txt`"")
    if ($inside) { & $ps -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Work $Work -Cleanup }
    for ($i = 0; $i -lt 60 -and -not (Test-Path "$Work\cleaned.txt"); $i++) { Start-Sleep -Milliseconds 250 }
    if ($failed) { "  logs kept in $Work" } else { Remove-Item $Work -Recurse -Force -ErrorAction SilentlyContinue }
    "$failed failed check(s)"
    exit $failed
}

# --- one case ---------------------------------------------------------------------------------------------------------
$dir = Join-Path $Work "$Side-$Case"; New-Item -ItemType Directory -Force $dir | Out-Null
$App = Join-Path $dir "$Case-$([guid]::NewGuid().ToString('N')).exe"; Copy-Item "$Work\DevicePlayer.exe" $App
$devices = @(& "$Work\DevicePlayer.exe" --devices | Select-Object -First 2)
$ghostErr = "$dir\ghostspawn.txt"; $result = [Collections.Generic.List[string]]::new()
function Check($ok, [string]$text) { $result.Add("$(if ($ok) { 'PASS' } else { 'FAIL' }) $Side ${Case}: $text") }
function On-Each([int]$from, [int]$to) { foreach ($d in $devices) { '--seg'; "$d|$from|$to" } }   # a session on every device
function Start-Hidden([string[]]$appArgs) {
    $p = Start-Process $Exe -ArgumentList (@('-v', '-t', '60', '--', "`"$App`"") + $appArgs) -NoNewWindow -PassThru -RedirectStandardError $ghostErr -RedirectStandardOutput "$dir\hidden.txt"
    $null = $p.Handle; $p
}
function Start-Own([string[]]$appArgs) {
    $p = Start-Process $App -ArgumentList $appArgs -WindowStyle Hidden -PassThru -RedirectStandardOutput "$dir\own.txt"; $null = $p.Handle; $p
}
function Wait-Log([string]$pattern, [int]$count = 1) {
    for ($i = 0; $i -lt 300; $i++) { $m = @(Select-String -Path $ghostErr -Pattern $pattern -ErrorAction SilentlyContinue); if ($m.Count -ge $count) { return $m[0] }; Start-Sleep -Milliseconds 50 }
}
function Wait-Muted { $null = Wait-Log 'muted session of pid' $devices.Count }
function Watchdog { $m = Wait-Log 'watchdog pid (\d+) started'; if ($m) { $w = Get-Process -Id ([int]$m.Matches[0].Groups[1].Value) -ErrorAction SilentlyContinue; if ($w) { $null = $w.Handle }; $w } }
# Starts a hidden run and force-kills it, with its watchdog frozen before it could look at anything; returns the frozen watchdog.
function Kill-BeforeWatchdog {
    $script:g = Start-Hidden (@('50') + (On-Each 0 50000))
    $id = [GhostSpawnTests.OutsideContainer]::WaitFor('ghostspawn', "--watchdog $($g.Id) ", '--start-detached', 15000)   # not the stub that starts it
    if ($id) { [GhostSpawnTests.OutsideContainer]::Freeze($id, $true) }
    Start-Sleep -Milliseconds 1000   # the app plays, muted
    $early = -not (Select-String -Path $ghostErr -Pattern 'watchdog pid .* ready' -Quiet)
    Stop-Process -Id $g.Id -Force; $g.WaitForExit()
    Check ($id -and $early) 'killed before the watchdog was ready (so this tests what it should)'
    $w = Get-Process -Id $id; $null = $w.Handle; $w
}
function Resume([int]$id) { [GhostSpawnTests.OutsideContainer]::Freeze($id, $false) }
# The copy's sessions: every one must be unmuted at the latest $graceMs after it opened, and stay so. 0: it must start unmuted.
function Check-Own([string]$what, [int]$sessions, [int]$graceMs) {
    $log = @(Get-Content "$dir\own.txt"); $opened = @($log -match ' open '); $bad = @()
    foreach ($o in $opened) {
        $at = [int]($o -split ' ')[0]; $seg = ($o -split ' ')[1]; $mutedAt = $null
        foreach ($l in $log -match " $seg ") { $t = [int]($l -split ' ')[0]; if ($l -match 'muted=1') { if ($t - $at -ge $graceMs) { $mutedAt = $t }; $last = 1 } else { $last = 0 } }
        if ($null -ne $mutedAt -or $last) { $bad += $seg }
    }
    Check ($opened.Count -eq $sessions -and $bad.Count -eq 0) "$what ($(($log | ForEach-Object { $_.Trim() }) -join '; '))"
}
$n = $devices.Count
$persist = 7000   # Windows writes a changed mute down ~5 s after the change
$g = $null
try {
    switch ($Case) {
        'while' {
            $g = Start-Hidden (@('50') + (On-Each 0 50000)); Wait-Muted; Start-Sleep -Milliseconds $persist
            (Start-Own (@('4') + (On-Each 0 3500))).WaitForExit()
            Check-Own 'a copy opened during the run has sound on every device' $n 1500
        }
        'while-stalled' {
            $g = Start-Hidden (@('50') + (On-Each 0 50000)); Wait-Muted; $null = Watchdog; Start-Sleep -Milliseconds $persist
            [GhostSpawnTests.OutsideContainer]::Freeze($g.Id, $true)
            try { (Start-Own (@('4') + (On-Each 0 3500))).WaitForExit() } finally { [GhostSpawnTests.OutsideContainer]::Freeze($g.Id, $false) }
            Check-Own 'a copy opened while ghostspawn is frozen starts with sound on every device' $n 0
        }
        'reopen' {
            $own = Start-Own (@('17') + (On-Each 0 6000) + (On-Each 11000 13000) + (On-Each 14500 16000)); Start-Sleep -Milliseconds 700
            $g = Start-Hidden (@('50') + (On-Each 0 50000)); $own.WaitForExit()
            Check-Own 'a copy that reopens its audio during the run keeps its sound' (3 * $n) 1500
        }
        'killed' {
            $g = Start-Hidden (@('50') + (On-Each 0 50000)); Wait-Muted; $wd = Watchdog; Start-Sleep -Milliseconds $persist
            Stop-Process -Id $g.Id -Force; Check ($wd -and $wd.WaitForExit(30000)) 'the watchdog has finished'
            (Start-Own (@('4') + (On-Each 0 3500))).WaitForExit()
            Check-Own 'a copy opened after that starts with sound on every device' $n 0
        }
        'killed-early' {
            $wd = Kill-BeforeWatchdog; Start-Sleep -Milliseconds 1000; Resume $wd.Id
            Check $wd.WaitForExit(30000) 'the watchdog has finished'
            (Start-Own (@('4') + (On-Each 0 3500))).WaitForExit()
            Check-Own 'a copy opened once the watchdog has finished starts with sound on every device' $n 0
        }
        'killed-gap' {
            $wd = Kill-BeforeWatchdog; $own = Start-Own (@('14') + (On-Each 0 13000)); Start-Sleep -Milliseconds 1500; Resume $wd.Id; $own.WaitForExit()
            Check-Own 'a copy opened right after the kill gets its sound back once the watchdog is up' $n 6000
        }
        'device-switch' {
            if ($n -lt 2) { Check $true 'skipped: needs two active playback devices'; break }
            $g = Start-Hidden @('13', '--seg', "$($devices[0])|0|3000", '--seg', "$($devices[1])|3500|12500"); $g.WaitForExit()
            (Start-Own (@('4') + (On-Each 0 3500))).WaitForExit()
            Check-Own 'a copy opened after the run starts with sound on both devices' $n 0
        }
        default { Check $false 'unknown case' }
    }
}
catch { Check $false "error: $_" }
finally { if ($g -and -not $g.HasExited) { Stop-Process -Id $g.Id -Force -ErrorAction SilentlyContinue } }
Set-Content -Path $Out -Value $result -Encoding utf8
exit 0
