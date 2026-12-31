# Parallel ghostspawn runs. Exit code = number of failed checks.
#  1. Three --screenshot WPF runs at once, each a window of its own colour: every PNG shows only its own window
#     (each run has its own desktop), DisableHWAcceleration stays 1 until the LAST of them exits, then is restored.
#  2. Three audio-muted runs of the same exe at once, one hard-killed while the other two still run: the journal stays
#     valid JSON with every live run's entry, the killed run's watchdog unmutes nothing of the others, and once all
#     have exited the journal is clean, no watchdog is left and a normal copy of the exe starts unmuted.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe",
    [switch]$KeepImages
)
$ErrorActionPreference = 'Continue'
$env:GHOSTSPAWN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)
Add-Type -AssemblyName System.Drawing
Add-Type -Path "$PSScriptRoot\AudioSessions.cs"
$Exe = (Resolve-Path $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-parallel-$PID"
New-Item -ItemType Directory -Force $work | Out-Null
$home_ = Join-Path $env:USERPROFILE '.ghostspawn'
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }

function Start-Ghost([string[]]$ghostArgs, [string[]]$command, [string]$errFile) {
    Start-Process $Exe -ArgumentList ($ghostArgs + @('--') + $command) -NoNewWindow -PassThru `
        -RedirectStandardError $errFile -RedirectStandardOutput "$errFile.out"
}
function Wait-Log([string]$file, [string]$pattern, [int]$tenths = 100) {
    for ($i = 0; $i -lt $tenths; $i++) {
        $m = Select-String -Path $file -Pattern $pattern -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($m) { return $m }
        Start-Sleep -Milliseconds 100
    }
}
function ChildPid([string]$errFile) {
    $m = Wait-Log $errFile 'CreateProcessW -> pid (\d+)' 50
    if ($m) { [uint32]$m.Matches[0].Groups[1].Value }
}
# Exact-colour pixel counts of a PNG, keyed by 0xRRGGBB.
function Count-Colors([string]$png, [int[]]$colors) {
    $bmp = [Drawing.Bitmap]::new($png)
    try {
        $data = $bmp.LockBits([Drawing.Rectangle]::new(0, 0, $bmp.Width, $bmp.Height), 'ReadOnly', [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $bytes = [byte[]]::new($data.Stride * $bmp.Height)
        [Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
        $bmp.UnlockBits($data)
    }
    finally { $bmp.Dispose() }
    $n = [GhostSpawnTests.Pixels]::Count($bytes, $colors)
    $count = @{}; for ($i = 0; $i -lt $colors.Count; $i++) { $count[$colors[$i]] = $n[$i] }
    $count
}
# A per-pixel loop in PowerShell takes ~10 s per full-screen PNG; this takes milliseconds.
Add-Type @'
namespace GhostSpawnTests {
  public static class Pixels {
    public static int[] Count(byte[] bgra, int[] colors) {
      var n = new int[colors.Length];
      for (int i = 0; i + 3 < bgra.Length; i += 4) {
        int rgb = (bgra[i + 2] << 16) | (bgra[i + 1] << 8) | bgra[i];
        for (int c = 0; c < colors.Length; c++) if (colors[c] == rgb) n[c]++;
      }
      return n;
    }
  }
}
'@

# --- 1. parallel --screenshot runs -----------------------------------------------------------------------
$wpfKey = 'HKCU:\Software\Microsoft\Avalon.Graphics'
function WpfSwitch { (Get-ItemProperty $wpfKey -ErrorAction SilentlyContinue).DisableHWAcceleration }
$wpfJournal = Join-Path $home_ 'wpf-render.json'
$wpfBefore = WpfSwitch
$fixture = (Resolve-Path "$PSScriptRoot\fixtures\color-wpf.ps1").Path
# Distinct colours AND layouts: a bleed of another run's window would add its colour to the PNG.
$runs = @(
    @{ Name = 'A'; Color = 0x2266CC; Left = 0;   Top = 0;   Timeout = 14 },
    @{ Name = 'B'; Color = 0xCC6622; Left = 300; Top = 200; Timeout = 7 },
    @{ Name = 'C'; Color = 0x22AA44; Left = 600; Top = 100; Timeout = 7 }
)
foreach ($r in $runs) {
    $r.Png = Join-Path $work "wpf-$($r.Name).png"; $r.Err = Join-Path $work "wpf-$($r.Name).txt"
    $cmd = @('powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$fixture`"",
        '-Color', ('#{0:X6}' -f $r.Color), '-Title', "GhostSpawn-parallel-$($r.Name)", '-Left', $r.Left, '-Top', $r.Top)
    $r.Proc = Start-Ghost @('-v', '-t', "$($r.Timeout)", '-s', "`"$($r.Png)`"") $cmd $r.Err
    $null = $r.Proc.Handle
}
$desktops = foreach ($r in $runs) { $m = Wait-Log $r.Err 'CreateDesktopW\("([^"]+)"' 50; if ($m) { $m.Matches[0].Groups[1].Value } }
Check (@($desktops).Count -eq 3 -and @($desktops | Select-Object -Unique).Count -eq 3) "screenshot: 3 runs, 3 distinct desktops ($($desktops -join ', '))"

# B and C end at ~7 s; A runs until ~14 s.
$runs[1].Proc.WaitForExit(); $runs[2].Proc.WaitForExit()
Start-Sleep -Milliseconds 500
if ($wpfBefore -eq 1) { 'SKIP wpf: DisableHWAcceleration is already 1 for this user (ghostspawn leaves it alone)' }
else {
    $owners = if (Test-Path $wpfJournal) { @((Get-Content $wpfJournal -Raw | ConvertFrom-Json).owners | ForEach-Object { $_.pid }) } else { @() }
    $aRunning = -not $runs[0].Proc.HasExited
    Check ($aRunning -and (WpfSwitch) -eq 1) "wpf: switch still 1 after B and C exited while A runs (value '$(WpfSwitch)', A running: $aRunning)"
    Check ($owners.Count -eq 1 -and $owners[0] -eq $runs[0].Proc.Id) "wpf: journal owners are exactly A's pid $($runs[0].Proc.Id) ($($owners -join ','))"
}
$runs[0].Proc.WaitForExit()
Start-Sleep -Milliseconds 300
Check ((WpfSwitch) -eq $wpfBefore -and -not (Test-Path $wpfJournal)) "wpf: restored after the last run ('$(WpfSwitch)', was '$wpfBefore') and no journal left"

$all = @($runs | ForEach-Object { $_.Color })
foreach ($r in $runs) {
    Check ($r.Proc.ExitCode -eq 124) "screenshot $($r.Name): exit code 124 on timeout (got $($r.Proc.ExitCode))"
    if (-not (Test-Path $r.Png)) { Check $false "screenshot $($r.Name): PNG written"; continue }
    $count = Count-Colors $r.Png $all
    $own = $count[$r.Color]
    $foreign = @($all | Where-Object { $_ -ne $r.Color } | ForEach-Object { '#{0:X6}={1}' -f $_, $count[$_] })
    $foreignPx = ($all | Where-Object { $_ -ne $r.Color } | ForEach-Object { $count[$_] } | Measure-Object -Sum).Sum
    Check ($own -gt 100000) ("screenshot $($r.Name): own window #{0:X6} captured ({1} exact pixels)" -f $r.Color, $own)
    Check ($foreignPx -eq 0) "screenshot $($r.Name): no pixel of the other runs' windows ($($foreign -join ', '))"
    $titles = @(Get-Content $r.Err | Where-Object { $_ -match '^\[ghostspawn\] screenshot: keep ' })
    Check (@($titles | Where-Object { $_ -match 'GhostSpawn-parallel-' -and $_ -notmatch "GhostSpawn-parallel-$($r.Name)" }).Count -eq 0) "screenshot $($r.Name): composited only its own window"
}

# --- 2. parallel audio-muted runs, one hard-killed -------------------------------------------------------------
$journal = Join-Path $home_ 'audio-journal.json'
$silence = (Resolve-Path "$PSScriptRoot\fixtures\play-silence.ps1").Path
function MuteOf([uint32]$procId) { @([GhostSpawnTests.AudioSessions]::List() | Where-Object { $_.Pid -eq $procId } | ForEach-Object { $_.Muted }) }
function Wait-Muted([uint32]$procId) { for ($i = 0; $i -lt 80; $i++) { $m = MuteOf $procId; if ($m -contains $true) { return $m }; Start-Sleep -Milliseconds 50 }; @() }
function Watchdogs {
    $owners = @($runs + $audio | ForEach-Object { $_.Proc.Id })
    @(Get-CimInstance Win32_Process -Filter "Name='ghostspawn.exe'" | Where-Object {
        $_.CommandLine -match '--watchdog (\d+) ' -and $owners -contains [int]$Matches[1]
    })
}
function JournalPids { if (Test-Path $journal) { @((Get-Content $journal -Raw | ConvertFrom-Json).entries | ForEach-Object { $_.pid }) } else { @() } }

$audio = @(
    # Headroom: the checks below take ~15 s, and powershell.exe alone needs 2-4 s to open its audio session under load.
    @{ Name = 'R1'; Timeout = 34 },
    @{ Name = 'R2'; Timeout = 60 },   # hard-killed below
    @{ Name = 'R3'; Timeout = 30 }
)
foreach ($r in $audio) {
    $r.Err = Join-Path $work "audio-$($r.Name).txt"
    $cmd = @('powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$silence`"", '-Seconds', '60')
    $r.Proc = Start-Ghost @('-v', '-t', "$($r.Timeout)") $cmd $r.Err
    $null = $r.Proc.Handle
}
foreach ($r in $audio) { $r.Child = ChildPid $r.Err; $r.Muted = Wait-Muted $r.Child }
Check (@($audio | Where-Object { $_.Muted -contains $true }).Count -eq 3) "audio: all 3 parallel runs muted their app ($(($audio | ForEach-Object { "$($_.Name) pid $($_.Child): $($_.Muted -join ',')" }) -join '; '))"
foreach ($r in $audio) { $null = Wait-Log $r.Err 'watchdog pid \d+ started' 50 }
Start-Sleep -Milliseconds 1000   # let every run's notifications and safety polls see the other runs' sessions
foreach ($r in $audio) {
    $m = MuteOf $r.Child
    Check ($m.Count -gt 0 -and -not ($m -contains $false)) "audio: $($r.Name)'s app pid $($r.Child) stays muted next to the other runs of the same exe ($($m -join ','))"
}
$crossUnmutes = @($audio | ForEach-Object { Get-Content $_.Err } | Where-Object { $_ -match 'outside the job' })
Check ($crossUnmutes.Count -eq 0) "audio: no run treated another run's process as the user's own copy ($($crossUnmutes.Count) log line(s))"

# Read the journal while the three runs and their watchdogs write it: every read must parse.
$reads = 0; $bad = 0; $sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.ElapsedMilliseconds -lt 2000) {
    $text = $null
    try { $text = [IO.File]::ReadAllText($journal) } catch { }   # mid-rename: try again
    if ($text) { $reads++; try { $null = $text | ConvertFrom-Json -ErrorAction Stop } catch { $bad++ } }
    Start-Sleep -Milliseconds 20
}
Check ($reads -gt 0 -and $bad -eq 0) "journal: $reads concurrent reads, $bad unparsable"
$pids = JournalPids
$missing = @($audio | Where-Object { $pids -notcontains $_.Proc.Id } | ForEach-Object { "$($_.Name)=$($_.Proc.Id)" })
Check ($missing.Count -eq 0) "journal: an entry for every running ghostspawn (missing: $($missing -join ', '); journal pids: $($pids -join ','))"

$victim = $audio[1]
Stop-Process -Id $victim.Proc.Id -Force
for ($i = 0; $i -lt 40 -and (JournalPids) -contains $victim.Proc.Id; $i++) { Start-Sleep -Milliseconds 100 }
Start-Sleep -Milliseconds 500
Check (-not ((JournalPids) -contains $victim.Proc.Id)) "kill: the killed run's watchdog released its journal entry"
Check (-not (Get-Process -Id $victim.Child -ErrorAction SilentlyContinue)) "kill: the killed run's app pid $($victim.Child) was ended by its watchdog"
foreach ($r in $audio[0], $audio[2]) {
    $m = MuteOf $r.Child
    Check ($m.Count -gt 0 -and -not ($m -contains $false)) "kill: $($r.Name)'s app pid $($r.Child) is still muted after the other run's watchdog ran ($($m -join ','))"
}
$pids = JournalPids
Check ($pids -contains $audio[0].Proc.Id -and $pids -contains $audio[2].Proc.Id) "kill: the running runs' journal entries survived ($($pids -join ','))"

$audio[0].Proc.WaitForExit(); $audio[2].Proc.WaitForExit()
# Watchdogs of clean exits leave at once; the killed run's waits for Windows' commit of the unmute (capped at 8 s).
for ($i = 0; $i -lt 120 -and (Watchdogs).Count -gt 0; $i++) { Start-Sleep -Milliseconds 100 }
Check ($audio[0].Proc.ExitCode -eq 124 -and $audio[2].Proc.ExitCode -eq 124) "audio: surviving runs exited normally on timeout ($($audio[0].Proc.ExitCode), $($audio[2].Proc.ExitCode))"
$left = @(JournalPids | Where-Object { ($audio | ForEach-Object { $_.Proc.Id }) -contains $_ })
Check ($left.Count -eq 0) "audio: no entry of these runs left in the journal ($($left -join ','))"
Check ((Watchdogs).Count -eq 0) "audio: no watchdog left ($((Watchdogs).ProcessId -join ','))"
$stray = @(Get-ChildItem $home_ -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '\.tmp$|\.corrupt-' })
Check ($stray.Count -eq 0) "journal: no temp or corrupt files left in $home_ ($($stray.Name -join ', '))"
$ours = @($runs + $audio | ForEach-Object { "$($_.Proc.Id)." })
$published = @(Get-ChildItem (Join-Path $home_ 'runs') -File -ErrorAction SilentlyContinue | Where-Object { $n = $_.Name; @($ours | Where-Object { $n.StartsWith($_) }).Count -gt 0 })
Check ($published.Count -eq 0) "runs: no published run of this test left ($($published.Name -join ', '))"
$p = Start-Process powershell -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$silence`"", '-Seconds', '8' -WindowStyle Hidden -PassThru
$m = @(); for ($i = 0; $i -lt 150 -and $m.Count -eq 0 -and -not $p.HasExited; $i++) { $m = @(MuteOf $p.Id); if ($m.Count -eq 0) { Start-Sleep -Milliseconds 100 } }
$p.WaitForExit()
Check ($m.Count -gt 0 -and -not ($m -contains $true)) "audio: a normal powershell.exe afterwards is NOT muted ($($m -join ','))"

if ($KeepImages) { "files kept in $work" } else { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
exit $failed
