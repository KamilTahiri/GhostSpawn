# End-to-end check: runs a GUI app through ghostrun and verifies that
#  - its process exists while ghostrun runs,
#  - none of its windows are on the visible (Default) desktop and it never became the foreground window,
#  - after the timeout ghostrun exits with 124 and no process of the app is left.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostRun\bin\Release\net10.0\win-x64\ghostrun.exe",
    [string]$App = 'notepad.exe',
    [string]$ProcessName = 'notepad',
    [int]$Timeout = 5,
    [string[]]$Extra = @('--wait-all')
)
$ErrorActionPreference = 'Stop'
$env:GHOSTRUN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)

Add-Type @'
using System; using System.Runtime.InteropServices; using System.Collections.Generic;
public static class W {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc f, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  public static int FgPid(IntPtr h) { uint p; GetWindowThreadProcessId(h, out p); return (int)p; }
  public static string Describe(IntPtr h) { uint p; GetWindowThreadProcessId(h, out p); try { return System.Diagnostics.Process.GetProcessById((int)p).ProcessName + " (pid " + p + ")"; } catch { return "pid " + p; } }
  public static List<uint> PidsWithWindows() {
    var l = new List<uint>();
    EnumWindows((h, _) => { uint p; GetWindowThreadProcessId(h, out p); l.Add(p); return true; }, IntPtr.Zero);
    return l;
  }
}
'@

$before = @(Get-Process $ProcessName -ErrorAction SilentlyContinue).Id
$fgBefore = [W]::GetForegroundWindow()
$err = Join-Path ([IO.Path]::GetTempPath()) "ghostrun_verify_$PID.txt"

$args_ = @('--verbose', '--timeout', "$Timeout") + $Extra + @('--', $App)
$p = Start-Process $Exe -ArgumentList $args_ -NoNewWindow -PassThru -RedirectStandardError $err
$null = $p.Handle   # cache the handle so ExitCode is available later
Start-Sleep -Seconds ([Math]::Max(2, $Timeout - 2))

$new = @(Get-Process $ProcessName -ErrorAction SilentlyContinue | Where-Object { $before -notcontains $_.Id })
$onDefault = [W]::PidsWithWindows() | Where-Object { $new.Id -contains $_ }
$fgDuring = [W]::GetForegroundWindow()

$p.WaitForExit()
Start-Sleep -Milliseconds 300
$left = @(Get-Process $ProcessName -ErrorAction SilentlyContinue | Where-Object { $before -notcontains $_.Id })

Get-Content $err | ForEach-Object { "  $_" }
Remove-Item $err -ErrorAction SilentlyContinue

$checks = [ordered]@{
    "process ran under ghostrun ($($new.Id -join ','))"   = $new.Count -gt 0
    'no window on the visible desktop'                     = @($onDefault).Count -eq 0
    # Only focus moving TO the wrapped app counts; the user switching between their own windows does not.
    "focus not taken by the app (foreground: $([W]::Describe($fgBefore)) -> $([W]::Describe($fgDuring)))" = $new.Id -notcontains [W]::FgPid($fgDuring)
    "ghostrun exit code 124 (got $($p.ExitCode))"          = $p.ExitCode -eq 124
    'no process left afterwards'                           = $left.Count -eq 0
}
$failed = 0
foreach ($k in $checks.Keys) { $ok = $checks[$k]; if (-not $ok) { $failed++ }; "{0} {1}" -f ($(if ($ok) { 'PASS' } else { 'FAIL' })), $k }
exit $failed
