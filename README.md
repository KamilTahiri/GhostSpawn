# GhostRun — "Xvfb for Windows"

`ghostrun` runs a command on its own invisible Windows desktop. Your terminal stays connected to the
command's stdin/stdout/stderr. Any windows the command or its children open appear on the hidden
desktop, so they never show on your screen and never take focus. When `ghostrun` exits, the whole
process tree is killed and the desktop is destroyed. By default, the command's audio is muted too.

```
ghostrun [options] -- <command> [args...]

  -v, --verbose          Log Win32 calls, desktop name, PIDs, audio and exit codes to stderr
  -t, --timeout <sec>    Kill the whole process tree after <sec> seconds (exit code 124)
  -d, --desktop <name>   Desktop name (default: GhostRun_<pid>); an existing one is reused
  -w, --wait-all         Wait until every process in the tree has exited, not just the main one
  -s, --screenshot <png> Before the processes are killed, save all visible windows (Z-order composite) as a PNG
  -g, --keep-gpu         With --screenshot: leave WPF hardware rendering on (see "WPF apps" below)
  -a, --allow-audio      Do not mute the command's audio (it is muted by default)
```

Exit codes: the command's own code · `124` timeout · `130` Ctrl+C / Ctrl+Break / console closed · `125` ghostrun error.

## Build and install

Requires the .NET 10 SDK to build. The published exe is self-contained, so the target machine needs no .NET.

```powershell
cd GhostRun
dotnet publish -c Release -o ..\publish                  # x64: publish\ghostrun.exe (single file, ~11 MB)
dotnet publish -c Release -r win-arm64 -o ..\publish-arm64  # native build for Windows on ARM
```

The project defaults to `win-x64`. That build also runs on ARM64 Windows 11 under emulation, but the
`win-arm64` build is native.

Put it on your PATH (per user, no admin rights needed):

```powershell
$dir = "$env:LOCALAPPDATA\Programs\GhostRun"
New-Item -ItemType Directory -Force $dir | Out-Null
Copy-Item .\publish\ghostrun.exe $dir -Force
$p = [Environment]::GetEnvironmentVariable('Path', 'User')
if (($p -split ';') -notcontains $dir) { [Environment]::SetEnvironmentVariable('Path', "$p;$dir", 'User') }
```

Then open a new terminal and run `ghostrun --help`.

## Tests

All test scripts are in `tests\` and run with Windows PowerShell 5.1 or PowerShell 7. Each one takes `-Exe <path>`;
the default is the Release build. Their exit code is the number of failed checks.

| Script | What it checks |
|---|---|
| `verify.ps1` | Notepad runs under ghostrun, no window appears on the visible desktop, the app never takes focus, exit code is 124, and no process is left |
| `signals-test.ps1` | Ctrl+Break gives exit code 130 and leaves no process behind. A hard `TerminateProcess` of ghostrun still kills the tree |
| `screenshot-tests.ps1` | Exact `#FFFFFF`/`#FF0000` pixels from Edge; a MessageBox composited on top of its parent with no DPI bands; a screen-wide WPF window whose 5 columns and far-left/far-right markers must all be present (WPF render switch restored afterwards); a hard-killed `--screenshot` run whose WPF switch the next run repairs |
| `audio-test.ps1` | The wrapped app's session is muted by the `OnSessionCreated` notification, other apps are untouched, the mute is restored, and `--allow-audio` works. After a hard kill, the journal is written to `%USERPROFILE%\.ghostrun` (nothing under `%LOCALAPPDATA%`), and the leftover mute is repaired. `-MessageBoxProbe` also checks where MessageBox sounds go (this plays one Windows error sound) |
| `cross-env\cross-env-test.ps1` | Run from inside an MSIX sandbox (an agent shell). It checks that a ghostrun inside and one outside the sandbox share the journal file and repair each other's force-kill leftovers |

Helpers: `check-colors.ps1` counts exact-color pixels. `check-png.ps1` checks that a PNG decodes and is not blank.
`AudioSessions.cs` lists Core Audio sessions. `fixtures\` contains a popup window and a silent audio player.

## Architecture

| File | Responsibility |
|---|---|
| `Program.cs` | Argument parsing, usage, maps exceptions to exit code 125 |
| `GhostRunner.cs` | Orchestration: desktop → job → suspended process → assign → audio muter → resume → wait → screenshot → kill → restore audio and WPF switch → close. Also the console control handler, PATH/PATHEXT resolution and argument quoting |
| `Screenshot.cs` | Z-order composite of all windows on the hidden desktop, written with a small built-in PNG encoder (no NuGet) |
| `WpfRendering.cs` | Turns WPF software rendering on for `--screenshot` runs (per-user switch, shared journal, crash repair) |
| `AudioMuter.cs` | Mutes the job's Core Audio sessions (session-created notifications plus a safety-net poll), restores them, and keeps the crash journal |
| `Native/Win32Desktop.cs` | `CreateDesktopW`, `CloseDesktop`, window station name, `EnumDesktopWindows` |
| `Native/Win32JobObject.cs` | `CreateJobObjectW` + `KILL_ON_JOB_CLOSE` and `DIE_ON_UNHANDLED_EXCEPTION`, assign, terminate, active count, PID list |
| `Native/Win32Process.cs` | `CreateProcessW` with `STARTUPINFOEX`, `lpDesktop`, `STARTF_USESTDHANDLES`, handle allowlist, `CREATE_SUSPENDED` |
| `Native/Win32Gdi.cs` | `SetThreadDesktop`, `PrintWindow`, DIB sections, DWM attributes, DPI-awareness APIs |
| `Native/Win32Audio.cs` | MMDevice/WASAPI session interfaces through the COM source generator (`[GeneratedComInterface]`), which is trim-safe |
| `Native/Win32Error.cs` | Turns `Marshal.GetLastWin32Error()` into descriptive `Win32Exception`s |

Flow:

1. `CreateDesktopW("GhostRun_<pid>", GENERIC_ALL)` in the current window station (looked up with
   `GetUserObjectInformationW`, normally `WinSta0`). The desktop is never switched to, so it gets no input and is never shown.
2. Create a job object with `KILL_ON_JOB_CLOSE`. If ghostrun dies in any way, including Task Manager or
   `TerminateProcess`, the kernel closes the handle and kills every process in the job.
3. `CreateProcessW(CREATE_SUSPENDED)` with `lpDesktop = "WinSta0\GhostRun_<pid>"`. The three std handles are
   duplicated as inheritable, passed with `STARTF_USESTDHANDLES`, and restricted with
   `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`, so no other handle of ghostrun leaks into the child tree.
4. `AssignProcessToJobObject`, then start the audio muter, then `ResumeThread`, so the child cannot start a
   grandchild before it is in the job. Children inherit both the job and the desktop: a process created without
   an explicit `lpDesktop` starts on its parent's desktop.
5. Wait for the main process, the timeout or a console event. Then take the screenshot, `TerminateJobObject`, wait
   until the job's active process count reaches 0, restore the audio mute state (and, for `--screenshot`, the WPF render switch), close the job, and `CloseDesktop`.

## Audio

By default, ghostrun mutes every Core Audio session (WASAPI `IAudioSessionManager2` → `ISimpleAudioVolume`) whose
process is in ghostrun's job, on every active playback device. Audio from other apps is never touched;
`--allow-audio` turns muting off.

Muting is event-driven:

1. Before the command is resumed, an audio thread (MTA) calls `GetSessionEnumerator` on each active playback
   endpoint. This mutes any session a job process already has, and it is also a prerequisite: without it,
   `RegisterSessionNotification` never delivers anything.
2. It then registers ghostrun's `IAudioSessionNotification` (a `[GeneratedComClass]`). When a job process creates
   a session, `OnSessionCreated` checks the session's PID against the job's PID list
   (`JobObjectBasicProcessIdList`) and calls `SetMute` right away. All bookkeeping, including journal I/O,
   happens after the mute. Measured: 1–2.5 ms from the callback to the completed `SetMute`, and in every run the
   app had not started its stream yet. The app was muted before it played anything.
3. A 500 ms safety-net poll re-enumerates sessions and picks up playback devices that appear later.
4. On shutdown, ghostrun calls `UnregisterSessionNotification` on every endpoint, releases its COM reference, and
   then restores the mute state as described below.

What is muted and what is not:

| Sound source | Muted? |
|---|---|
| Audio the app or its child processes play themselves (browser tabs, media players, games, `SoundPlayer`, WASAPI/XAudio2/DirectSound) | Yes, from the moment the session is created, before the stream starts |
| `MessageBox` / `MessageBeep` / system event sounds | **No.** Windows plays them through the shared **System Sounds** session, which belongs to no single process (`IsSystemSoundsSession`). Muting it would silence every app's system sounds, so ghostrun leaves it alone. Measured: a MessageBox under ghostrun created no session of its own, and the System Sounds peak reached 0.285 |
| Audio played on the app's behalf by another process outside the job (for example a sound sent to an external service) | No |
| A session the notification misses (for example, one on a playback device plugged in mid-run) | Within the 500 ms safety-net poll |

**Why ghostrun restores the original mute state:** Windows' volume mixer remembers mute per application. It was
verified that after a session of `powershell.exe` is muted, the next normal `powershell.exe` also starts muted,
whether the first one exited or was killed. ghostrun therefore:

- records each session's original mute state;
- restores it after the processes have been killed. Setting the mute on the expired session still updates the
  remembered value, and since nothing is playing any more, no sound can leak;
- keeps a journal, `%USERPROFILE%\.ghostrun\audio-journal.json`, of apps that are muted but not yet restored
  (`GHOSTRUN_HOME` overrides the folder). If ghostrun itself is killed with `TerminateProcess` (for example by an
  agent's tool timeout) before it can restore, the next ghostrun run that sees that app treats it as originally
  unmuted, which repairs it. Until then the app stays muted on its own; unmute it in the Volume mixer if needed.

  The journal is deliberately **not** under `%LOCALAPPDATA%`. When ghostrun is started from an MSIX-packaged app
  (such as the Claude desktop app), Windows silently redirects files created under `%LOCALAPPDATA%` into the
  package's `LocalCache` folder. A terminal run and an agent run would then each keep their own journal, and
  neither could repair the other's leftovers. The user profile root is not virtualized.
  `tests\cross-env\cross-env-test.ps1` proves this. It force-kills a ghostrun inside the sandbox, has a ghostrun
  started outside the sandbox (via explorer) repair it, and then does the same in the other direction. It also
  shows that a `%LOCALAPPDATA%` file created inside is invisible outside. A leftover
  `%LOCALAPPDATA%\GhostRun\audio-restore.txt` from version 0.1 is migrated once, then deleted.

## Portability

- **No machine-specific values.** DPI scaling is computed for each window, as the ratio between its rectangle in
  its own DPI context and its physical rectangle, so it works at any scale (100%, 125%, 150%, 200%, mixed-DPI
  monitors). The only scale tested live is 125%. On a 100% display the logical and physical rectangles are equal,
  and the direct path is taken.
- **Locale-independent.** Window filtering uses registered window class names, which Windows never translates; it
  does not look at window titles. Number parsing uses the invariant culture. Paths come from `PATH`, `PATHEXT`,
  `ComSpec` and the window station name.
- **Audio** enumerates every active playback endpoint, so it works with any default device, headsets or HDMI.
- The test scripts find Edge in both `Program Files` locations and skip the color test when Edge is missing.

## Win32 edge cases found while testing

- **Launcher stubs exit immediately.** On Windows 11, `C:\Windows\System32\notepad.exe` only starts the packaged
  Notepad and exits with 0. By default ghostrun stops when the main process exits, so `ghostrun -- notepad.exe`
  ends at once and kills the real Notepad. Use `--wait-all` for stubs and for `cmd /c start app.exe`.
  The packaged Notepad still opened on the hidden desktop and inside the job, so both desktop and job inheritance hold through the stub.
- **Single-instance apps can escape.** If an app that is already running on your visible desktop is handed the
  request (Windows 11 Notepad, Chrome/Edge with an open profile, VS Code), the new process passes its arguments to the
  existing instance and exits. The window then opens on your normal desktop. For browsers, use a separate profile
  (`--user-data-dir=...`) so a new instance starts inside ghostrun.
- **Apps restore their session.** Windows 11 Notepad reopened the user's last tabs on the hidden desktop. It is killed at the end like any other process.
- **`cmd.exe` / PowerShell** need nothing special. They run on the hidden desktop and pass `lpDesktop` on to
  their children implicitly. Console programs share ghostrun's console (its window stays where it is). A console
  child started with its own new console gets that console on the hidden desktop.
- **Batch files**: `CreateProcessW` only appends `.exe` when it searches, so `ghostrun -- npm test` would fail.
  ghostrun resolves the program through `PATH`/`PATHEXT` itself and runs `.cmd`/`.bat` as
  `cmd.exe /d /s /c "..."`. Characters that cmd treats specially (`%`, `^`, `&`) in arguments are still interpreted by cmd.
- **Ctrl+C reaches both processes.** The child shares the console, so it gets the event too. ghostrun's handler
  returns `TRUE` and terminates the job. Programs that put the console in raw mode (Claude Code and other TUIs)
  get Ctrl+C as a keystroke, not as a signal, so ghostrun is not interrupted by them. On console close,
  Windows kills ghostrun about 5 s after the handler returns, so cleanup finishes inside the handler.
- **Crash dialogs**: `DIE_ON_UNHANDLED_EXCEPTION` stops a crashing child from waiting on a Windows Error Reporting dialog that nobody can see.
- **Windows PowerShell 5.1 mangles arguments with embedded `"`** when it calls any native exe, not only ghostrun.
  Use `cmd` or PowerShell 7.3 or later to pass such arguments.
- **Desktop heap**: each desktop uses session desktop heap. Hundreds of parallel ghostrun instances can run out of it.

## Screenshots

`--screenshot` runs just before `TerminateJobObject` (on timeout, exit or Ctrl+C) and saves the hidden desktop as it
would look on screen.

1. A new worker thread joins the hidden desktop (`SetThreadDesktop`; `BitBlt` from a desktop that is never shown
   gives black) and switches to per-monitor-v2 DPI awareness.
2. `EnumDesktopWindows` lists the top-level windows, topmost first. ghostrun keeps every visible one, including
   dialogs, message boxes, popups, owned windows (`GW_OWNER`), small windows and windows without a title. It skips:
   invisible, minimized, zero-size, DWM-cloaked (`DWMWA_CLOAKED`), fully transparent layered (`LWA_ALPHA` = 0),
   off-screen, and Windows' keyboard-layout indicator. That last one is matched by its window classes,
   `UAC_InputIndicatorOverlayWnd` and `UAC Input Indicator`: the input-language badge that text-input services
   create in the app's process at the screen corner of a desktop without a taskbar.
3. Each window is rendered with `PrintWindow(PW_RENDERFULLCONTENT)`, which also handles DirectComposition, XAML and
   Chromium content. Windows that draw nothing are dropped.
4. The canvas is the bounding box of the windows' visible frames (`DWMWA_EXTENDED_FRAME_BOUNDS`). The invisible
   resize borders are cropped, so they can't paint a band over the window underneath. Windows are drawn
   bottom-to-top in Z-order, so modal dialogs land on top of their parent.
5. The PNG is opaque 24-bit RGB (color type 2), and alpha is never written. Opaque pixels are copied byte for byte.

Edge cases this handles (all reproduced while testing):

- **DPI-unaware windows** (for example WinForms under Windows PowerShell 5.1) paint at 96 DPI, and DWM stretches
  them on screen. ghostrun reads the window rectangle in the window's own DPI context. If it differs from the
  physical one, it renders at that size and stretches with `HALFTONE`. Without this, the capture gets black bands.
  `GetDpiForWindow` can't detect the case because it reports 96 for unaware windows.
- **Transparent rounded popups** (Edge/Chromium dialogs and menus) come back from `PrintWindow` with an opaque black
  margin. For owned or captionless windows whose border is mostly pure black, ghostrun flood-fills that black from
  the edges and treats it as transparent. Windows that do return real alpha (premultiplied) are blended. Plain GDI
  windows report alpha 0 everywhere, and those are copied as opaque.
- **WPF apps capture blank, or only partly** (e.g. a gallery showing 2.5 of its 5 columns, with the rest missing).
  Hardware-rendered WPF presents its Direct3D frames in a way that never reaches the window's surface on a desktop
  that is never shown. `PrintWindow`, `BitBlt` and even the app's own window DC return white, or a stale frame
  painted before the first Direct3D present. Window size, work area and `GetSystemMetrics` are the same as on the
  visible desktop, so neither the app's layout nor ghostrun's cropping is at fault, and `--maximize` would not help.
  Software-rendered WPF paints into that surface and captures exactly. WPF only has a per-user switch,
  `HKCU\Software\Microsoft\Avalon.Graphics\DisableHWAcceleration`, which each WPF process reads when it starts
  rendering. So for `--screenshot` runs ghostrun sets it to 1 before the command starts and puts the original back
  after the kill:
  - The original state goes in a journal (`%USERPROFILE%\.ghostrun\wpf-render.json`) together with the owning ghostrun PIDs.
  - Overlapping runs share it, and the last one to finish restores the switch.
  - A run that finds a journal whose owners are all dead (ghostrun was hard-killed) repairs the switch first.
  - A user who already set the value to 1 is left alone.

  Side effect: a WPF app *you* start while a `--screenshot` run is active also renders in software, which looks
  the same and uses a bit more CPU. Use `--keep-gpu` to opt out.
  With `--verbose`, a window that comes back as one flat colour gets a hint naming this cause. Other apps that
  present their frames with Direct3D/OpenGL in the same way can show the same symptom.
- **"Dimmed" captures** come from the app, not from ghostrun. Even with a fresh `--user-data-dir`, Edge signs in
  with the Windows account and shows a "sync" modal with a dark overlay over the page. The composite now shows that
  dialog. For color checks, use `--inprivate`.
