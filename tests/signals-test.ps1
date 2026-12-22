# Ctrl+Break and hard-kill tests: ghostspawn runs Notepad (with --wait-all) in its own process group.
#  - Ctrl+Break: ghostspawn exits with 130 and Notepad is gone.
#  - TerminateProcess(ghostspawn): KILL_ON_JOB_CLOSE still kills Notepad.
# Exit code = number of failed checks.
param([string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe")
$env:GHOSTSPAWN_NO_TRAY = '1'   # no notification-area icon for these runs (tray-test.ps1 covers it)
$Exe = (Resolve-Path $Exe).Path
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class K {
  [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] public struct SI { public int cb; public string r, d, t; public int x,y,xs,ys,xc,yc,fa,fl; public short sw, cr; public IntPtr r2, i, o, e; }
  [StructLayout(LayoutKind.Sequential)] public struct PI { public IntPtr hp, ht; public int pid, tid; }
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CreateProcessW(string a, System.Text.StringBuilder c, IntPtr pa, IntPtr ta, bool inh, uint f, IntPtr env, string cwd, ref SI si, out PI pi);
  [DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint ev, uint group);
  [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
  [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr h, out uint c);
  public static PI Start(string cmd) { var si = new SI(); si.cb = Marshal.SizeOf(si); PI pi;
    if (!CreateProcessW(null, new System.Text.StringBuilder(cmd), IntPtr.Zero, IntPtr.Zero, false, 0x200 /*CREATE_NEW_PROCESS_GROUP*/, IntPtr.Zero, null, ref si, out pi)) throw new System.ComponentModel.Win32Exception();
    return pi; }
}
'@
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }
# A terminated process can stay listed briefly while Windows tears it down (longer under load): poll for up to 3 s.
function Wait-NoNotepads($before) { for ($i = 0; $i -lt 30 -and (New-Notepads $before) -gt 0; $i++) { Start-Sleep -Milliseconds 100 }; New-Notepads $before }
function New-Notepads($before) { @(Get-Process notepad -ErrorAction SilentlyContinue | Where-Object { $before -notcontains $_.Id }).Count }

$before = @(Get-Process notepad -ErrorAction SilentlyContinue).Id
$pi = [K]::Start("`"$Exe`" --wait-all -- notepad.exe")
Start-Sleep 2
$running = New-Notepads $before
[void][K]::GenerateConsoleCtrlEvent(1, [uint32]$pi.pid)
[void][K]::WaitForSingleObject($pi.hp, 10000); $code = 0; [void][K]::GetExitCodeProcess($pi.hp, [ref]$code)
$left = Wait-NoNotepads $before
Check ($running -gt 0 -and $code -eq 130 -and $left -eq 0) "Ctrl+Break: exit $code, notepad running before: $running, left after: $left"

$before = @(Get-Process notepad -ErrorAction SilentlyContinue).Id
$pi = [K]::Start("`"$Exe`" --wait-all -- notepad.exe")
Start-Sleep 2
$running = New-Notepads $before
Stop-Process -Id $pi.pid -Force
$left = Wait-NoNotepads $before
Check ($running -gt 0 -and $left -eq 0) "hard kill of ghostspawn: notepad running before: $running, left after: $left"
exit $failed
