# Audio muting tests for ghostrun. Exit code = number of failed checks.
# Uses tests\fixtures\play-silence.ps1 (a looping SILENT wav): it creates a real audio session, but nothing is audible.
# The MessageBox probe at the end (-MessageBoxProbe) plays one Windows error sound.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostRun\bin\Release\net10.0\win-x64\ghostrun.exe",
    [switch]$MessageBoxProbe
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
Start-Sleep -Milliseconds 2000
Stop-Process -Id $g.Id -Force; Start-Sleep -Milliseconds 800
$journal = Join-Path $env:USERPROFILE '.ghostrun\audio-journal.json'
$entries = if (Test-Path $journal) { @((Get-Content $journal -Raw | ConvertFrom-Json).apps) } else { @() }
Check (@($entries | Where-Object { $_ -match 'powershell\.exe' }).Count -gt 0) "hard kill: journal entry for powershell.exe written to $journal"
# Resolve the (wildcard) folders first: Get-ChildItem -Recurse on a wildcard that matches nothing makes
# Windows PowerShell walk the whole Packages tree looking for that name.
$stray = @(Get-Item "$env:LOCALAPPDATA\GhostRun", "$env:LOCALAPPDATA\Packages\*\LocalCache\Local\GhostRun" -ErrorAction SilentlyContinue |
    ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Recurse -File -ErrorAction SilentlyContinue })
Check ($stray.Count -eq 0) "hard kill: no journal under %LOCALAPPDATA% (real or MSIX-redirected): $($stray.FullName -join ', ')"
$stuck = Normal-Run-Muted
"  after TerminateProcess(ghostrun), a normal powershell.exe starts muted: $($stuck -join ',') (expected: the mute persisted)"
$g = Start-Ghost @('-v', '-t', '3') "$tmp\4.txt"; $null = ChildPid "$tmp\4.txt"; $g.WaitForExit()
Get-Content "$tmp\4.txt" | Where-Object { $_ -match 'audio: muted' } | ForEach-Object { "  $_" }
$healed = Normal-Run-Muted
Check ($healed.Count -gt 0 -and -not ($healed -contains $true)) "hard kill: next ghostrun run repaired the leftover mute ($($healed -join ','))"
Check (-not (Test-Path $journal)) "hard kill: journal emptied (file removed) after the repair"

# --- 4. MessageBox sound routing (optional, audible) --------------------------------------------------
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
