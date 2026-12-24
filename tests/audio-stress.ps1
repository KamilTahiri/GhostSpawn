# Deadlock test for the audio muter. Exit code = number of failed checks.
# Several runs are muted and unmuted in quick succession (each toggle makes the audio thread list every session) while
# other apps keep opening audio sessions (each one calls back into ghostspawn on an audio-service thread). A run whose
# audio thread hangs stops answering toggles and cannot restore the mute when it ends. Everything played is silent.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe",
    [int]$Seconds = 25,
    [int]$Runs = 3
)
$Exe = (Resolve-Path $Exe).Path
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }
$work = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-stress-$PID"; New-Item -ItemType Directory -Force $work | Out-Null
$saved = $env:GHOSTSPAWN_HOME, $env:GHOSTSPAWN_NO_TRAY
$env:GHOSTSPAWN_HOME = "$work\home"; $env:GHOSTSPAWN_NO_TRAY = '1'   # own journal and run list
$player = "$work\StressPlayer.exe"; $outsider = "$work\StressOutsider.exe"
Add-Type -Path "$PSScriptRoot\fixtures\SilencePlayer.cs" -OutputAssembly $player -OutputType ConsoleApplication
Copy-Item $player $outsider
try {
    $ghosts = foreach ($i in 1..$Runs) {
        $p = Start-Process $Exe "-v -t $($Seconds + 40) -- `"$player`" $($Seconds + 40)" -WindowStyle Hidden -PassThru -RedirectStandardError "$work\$i.err" -RedirectStandardOutput "$work\$i.out"
        $null = $p.Handle; [pscustomobject]@{ Proc = $p; Err = "$work\$i.err"; Events = @{} }
    }
    foreach ($g in $ghosts) {
        for ($t = 0; $t -lt 150 -and -not (Select-String -Path $g.Err -Pattern 'muted session of pid' -Quiet -ErrorAction SilentlyContinue); $t++) { Start-Sleep -Milliseconds 100 }
        $start = (Get-ChildItem "$env:GHOSTSPAWN_HOME\runs" -Filter "$($g.Proc.Id).*.job" | Select-Object -First 1).BaseName.Split('.')[1]
        foreach ($k in 'Mute', 'Unmute', 'Stop') { $g.Events[$k] = [Threading.EventWaitHandle]::OpenExisting("Local\GhostSpawn.$k.$($g.Proc.Id).$start") }
    }
    $sw = [Diagnostics.Stopwatch]::StartNew(); $n = 0; $opened = 0
    while ($sw.Elapsed.TotalSeconds -lt $Seconds) {
        $kind = if ($n++ % 2) { 'Mute' } else { 'Unmute' }
        foreach ($g in $ghosts) { $null = $g.Events[$kind].Set() }
        if ($n % 4 -eq 0) { $null = Start-Process $outsider '1' -WindowStyle Hidden -PassThru; $opened++ }
        Start-Sleep -Milliseconds 25
    }
    Start-Sleep -Milliseconds 2500   # the last outsiders end
    "  $n toggle rounds, $opened sessions opened by other processes"
    foreach ($g in $ghosts) {
        # Still answering? One more toggle each way must show up in its log.
        $before = @(Select-String -Path $g.Err -Pattern "the job's audio on request").Count
        foreach ($k in 'Unmute', 'Mute', 'Unmute') { $null = $g.Events[$k].Set(); Start-Sleep -Milliseconds 700 }
        $after = @(Select-String -Path $g.Err -Pattern "the job's audio on request").Count
        Check ($after -ge $before + 2) "stress: run $($g.Proc.Id) still answers toggles ($before before, $after after)"
        $null = $g.Events['Stop'].Set()
    }
    foreach ($g in $ghosts) {
        Check ($g.Proc.WaitForExit(25000) -and $g.Proc.ExitCode -eq 130) "stress: run $($g.Proc.Id) stops with 130"
        Check (-not (Select-String -Path $g.Err -Pattern 'restore did not finish' -Quiet)) "stress: run $($g.Proc.Id) restored the mute"
    }
    $j = if (Test-Path "$env:GHOSTSPAWN_HOME\audio-journal.json") { Get-Content "$env:GHOSTSPAWN_HOME\audio-journal.json" -Raw | ConvertFrom-Json }
    Check (@($j.apps | Where-Object { $_ }).Count + @($j.entries | Where-Object { $_ }).Count -eq 0) 'stress: no journal entry left'
}
finally {
    $env:GHOSTSPAWN_HOME, $env:GHOSTSPAWN_NO_TRAY = $saved
    Get-Process StressPlayer, StressOutsider -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$work\*" } | Stop-Process -Force -ErrorAction SilentlyContinue
    $store = 'HKCU:\SOFTWARE\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore'
    Get-ChildItem $store -ErrorAction SilentlyContinue | Where-Object { "$($_.GetValue(''))" -match [regex]::Escape((Split-Path $work -Leaf)) } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failed) { "  logs kept in $work" } else { for ($i = 0; $i -lt 20 -and (Test-Path $work); $i++) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 200 } }
exit $failed
