# GhostSpawn

**Xvfb for Windows — run Windows GUI apps on a hidden desktop, muted, for AI agents and automated tests.**

```powershell
ghostspawn -t 60 -- npm run test:e2e
```

Windows has no headless display. Every WinForms, WPF, Electron or non-headless browser window opens on your screen
and steals focus, whether it comes from a UI test, a build step that launches a GUI, or an **AI coding agent**
that runs your app to check its work. `ghostspawn` gives the command its own private, never-shown desktop:

- **Hidden windows.** The command's windows, and those of every child process, open on the hidden desktop. They
  never appear on your screen and never take focus.
- **Same terminal.** stdin, stdout and stderr stay in your terminal, and the exit code is passed through.
- **No leftovers.** The whole process tree runs in a kill-on-close Job Object, so it dies when `ghostspawn` exits,
  even if `ghostspawn` itself is killed.
- **Screenshots.** `--screenshot` saves the hidden desktop as a PNG before the processes are killed, with exact
  colours. Every window is drawn in Z-order, dialogs on top.
- **Silent by default.** Audio from the command is muted, and the original mute state of each app is restored afterwards.
- **A tray icon while it runs.** A small ghost in the notification area lists the active runs with a live timer, and
  mutes, unmutes or stops any of them cleanly. It exists only while something runs.

It is a single self-contained `.exe` (no .NET runtime needed) built from plain Win32 calls, with no NuGet dependencies.

## Quick start

Requirements: Windows 10 version 1703 or later (developed and tested on Windows 11). The release binaries are
self-contained, so no .NET runtime is needed.

### Option 1: one-command install (recommended)

```powershell
irm https://raw.githubusercontent.com/KamilTahiri/GhostSpawn/main/install.ps1 | iex
```

[`install.ps1`](install.ps1) downloads the latest release for your machine (x64 or ARM64), refuses it unless its
SHA-256 matches the release's `SHA256SUMS.txt`, puts `ghostspawn.exe` in `%LOCALAPPDATA%\Programs\GhostSpawn` and adds
that folder to your user `PATH` if it is not there yet. Run it again to update. Read it first if you like: it is short.
Saved as a file it takes `-Version v0.4.0`, `-InstallDir <dir>`, `-Arch x64|arm64` and `-NoPath`.

> **The binary is not code-signed.** Windows Defender SmartScreen may show "Windows protected your PC" the first
> time you run it (choose *More info → Run anyway*). Files downloaded in a browser can also be unblocked with
> `Unblock-File .\ghostspawn.exe`. If you'd rather not trust a prebuilt binary, compare it with `SHA256SUMS.txt`
> or build it yourself (option 3).

### Option 2: download a release by hand

1. Download the zip for your machine from [GitHub Releases](https://github.com/KamilTahiri/GhostSpawn/releases/latest):
   `ghostspawn-<version>-win-x64.zip` for Intel/AMD PCs, `ghostspawn-<version>-win-arm64.zip` for Windows on ARM.
2. Optionally check it against `SHA256SUMS.txt` from the same release:
   `Get-FileHash .\ghostspawn-*-win-x64.zip -Algorithm SHA256` must match the listed hash.
3. Extract `ghostspawn.exe` to a folder on your `PATH`, or install it for the current user (no admin rights needed):

```powershell
$dir = "$env:LOCALAPPDATA\Programs\GhostSpawn"
New-Item -ItemType Directory -Force $dir | Out-Null
Expand-Archive .\ghostspawn-*-win-x64.zip $dir -Force
$p = [Environment]::GetEnvironmentVariable('Path', 'User')
if (($p -split ';') -notcontains $dir) { [Environment]::SetEnvironmentVariable('Path', "$p;$dir", 'User') }
```

Open a new terminal and run `ghostspawn --help`.

### Option 3: build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/KamilTahiri/GhostSpawn.git
cd GhostSpawn\GhostSpawn
dotnet publish -c Release -o ..\publish                      # x64:   ..\publish\ghostspawn.exe (~11 MB)
dotnet publish -c Release -r win-arm64 -o ..\publish-arm64   # ARM64: native build for Windows on ARM
```

The x64 build also runs on ARM64 Windows 11 under emulation; the `win-arm64` build is native. Copy
`publish\ghostspawn.exe` to a folder on your `PATH` (for example the `$dir` above).

## Usage

```
ghostspawn [options] -- <command> [args...]
```

| Option | Description |
|---|---|
| `-t`, `--timeout <sec>` | Kill the whole process tree after `<sec>` seconds (exit code `124`). Always set one for apps that do not exit on their own. |
| `-w`, `--wait-all` | Wait until every process in the tree has exited, not just the main one. Needed for launcher stubs (Windows 11 `notepad.exe`) and `cmd /c start app.exe`. |
| `-s`, `--screenshot <png>` | Just before the processes are killed, save the hidden desktop as a PNG: every visible window, composited in Z-order. |
| `-g`, `--keep-gpu` | With `--screenshot`: leave WPF hardware rendering on (see [WPF apps](#wpf-apps-and-gpu-rendering)). |
| `-a`, `--allow-audio` | Do not mute the command's audio (muted by default); the tray icon can still mute it live. |
| `--no-tray` | Do not show the [tray icon](#tray-icon) for this run (`GHOSTSPAWN_NO_TRAY=1` does the same for every run). |
| `-v`, `--verbose` | Log the Win32 calls, desktop name, PIDs, windows on the hidden desktop, audio and cleanup steps to stderr. |
| `-d`, `--desktop <name>` | Desktop name (default `GhostSpawn_<pid>_<guid>`, unique per run); an existing desktop with that name is reused, so parallel runs must not pass the same name. |
| `-h`, `--help` | Show help. |

If you leave out `--`, the first argument that is not an option starts the command.

**Exit codes**

| Code | Meaning |
|---|---|
| *n* | The command's own exit code |
| `124` | `--timeout` reached |
| `130` | Ctrl+C, Ctrl+Break, the console window was closed, or *Stop* in the [tray icon](#tray-icon) |
| `125` | ghostspawn itself failed (bad arguments, a Win32 error) |

### Warnings

When the app is already running outside ghostspawn in your login session (same exe path, not in this
run's job, not in another ghostspawn run), ghostspawn writes one line to stderr before the command starts, then carries on:

```
ghostspawn: warning: already-running exe="C:\...\Code.exe" pids=1234,5678 hint="..."
```

If that happened, the main process then exits with `0` within 10 s, and no window of the command ever appeared on
the hidden desktop, the command most likely handed its work to that other copy (see
[Known limitations](#known-limitations)). ghostspawn adds a second line at the end of the run:

```
ghostspawn: warning: likely-handoff exe="C:\...\Code.exe" exit=0 elapsed=6.1s hint="..."
```

Shells and runtimes (`powershell`, `pwsh`, `cmd`, `conhost`, `node`, `dotnet`, `python`, `pythonw`, `java`, `wt`) and ghostspawn itself
never trigger it, because copies of them always run; a `.cmd`/`.bat` command runs as `cmd.exe`. The warning says
nothing about which app is risky: it only reports the other copy. `GHOSTSPAWN_NO_INSTANCE_WARNING=1` turns both lines off.

### Tray icon

While at least one run is active, a ghost icon sits in the notification area: white on a dark taskbar, near-black on a
light one, drawn at the exact small-icon size for the taskbar's DPI and redrawn when the theme or DPI changes. Its
tooltip shows how many runs are active (`GhostSpawn — 2 running`). A left or right click (or Enter on the focused icon)
opens a small flyout beside the icon:

```
GhostSpawn — 2 running
[icon] notepad.exe                         [🔇]  [ Stop ]
       Running 1m 05s · Muted
[icon] msedge.exe                          [🔊]  [ Stop ]
       Running 12s · Sound on
[ Stop all ]
```

- Each run shows its program's own icon (a console glyph for console programs), its name and a live elapsed timer.
  Clicking the name or icon does nothing.
- The speaker button mutes or unmutes that run's audio live. A run starts muted, or unmuted with `--allow-audio`, and
  either way it can be switched at any time. The run itself makes the change through its own muter, so the original
  mute state of each app is still restored when it ends.
- *Stop*, on the right, stops that run at once. *Stop all*, at the bottom and well away from the run rows, is only
  there with two or more runs. There are no confirmation dialogs.
- The flyout opens beside the icon, never under the cursor, with rounded corners and a border matching the light or
  dark theme. A click outside it, Esc, or a click on the icon closes it, and neither that click nor a double-click
  opens it again.

*Stop* ends that run the same way a timeout does: the job is terminated, the audio and WPF state are
restored, and ghostspawn exits with `130` after writing `ghostspawn: stop requested from the tray icon; ending the command`
to stderr. The icon disappears 3 s after the last run ends (so back-to-back runs keep one steady icon), and its helper process exits.
Windows 11 puts a newly registered tray icon in the `^` (*Show hidden icons*) overflow until you pin it to the taskbar.

- The icon comes from a small helper, `ghostspawn --tray`, started on demand on the visible desktop by the first run, and
  never part of any run. Runs started while it is up just appear in its flyout. It uses no UI framework, only
  `Shell_NotifyIconW`, a hidden window and a plain Win32 popup window drawn with GDI.
- Mute, unmute and stop reach the run through named events it owns; the helper never touches audio itself.
- A failure of the helper never affects a run. In sessions without a visible desktop (services, session 0) it is not
  started at all.
- `--no-tray` or `GHOSTSPAWN_NO_TRAY=1`: no helper is started for that run, and the run is neither listed in nor keeps up
  an icon that other runs started.
- If a run asked to stop is still there 20 s later, the helper terminates that ghostspawn. Its watchdog, or the next run,
  then repairs the audio and WPF state as after any other kill.
- The helper logs to `%USERPROFILE%\.ghostspawn\tray.log`.

### Examples

```powershell
# Run a test suite that opens windows, without them ever showing up
ghostspawn -t 300 -- dotnet test

# npm scripts (.cmd shims are resolved through PATH/PATHEXT)
ghostspawn -t 120 -- npm run test:e2e

# Start a GUI app for 10 seconds and capture what it shows
ghostspawn -t 10 -w -s app.png -- .\bin\Debug\MyApp.exe

# A launcher stub: wait for the real app, not just the stub
ghostspawn -t 5 -w -s notepad.png -- notepad.exe

# See exactly what happens
ghostspawn -v -t 5 -- notepad.exe
```

**Browsers** need a fresh, temporary profile. Your open browser holds a lock on its profile, and Chromium looks for
the running instance only on its own desktop, so it does not find yours. It exits without showing anything (Edge 159,
measured: exit code `21`, "Failed to create a ProcessSingleton"):

```powershell
ghostspawn -t 15 -w -s page.png -- msedge --user-data-dir=$env:TEMP\gs-edge --no-first-run --no-default-browser-check https://example.com
```

Add `--inprivate` (Edge) when you check page colours. Even a fresh Edge profile signs in with the Windows account and
shows a "sync" dialog that dims the page. Chrome works the same way, without `--inprivate`. Delete the profile folder afterwards.

## Using with AI coding agents

An agent that runs your app to check its work opens windows over yours, takes focus, and can leave a forgotten app
running. Put a rule like this at the **top** of the agent's instructions (`CLAUDE.md`, `AGENTS.md`, Cursor rules):

```markdown
## GUI launches: use ghostspawn (mandatory)
- Every command that opens a window runs as `ghostspawn -t <sec> [-w] [-s shot.png] -- <command>`: GUI apps,
  Electron/WinForms/WPF apps, non-headless browsers, UI tests, and scripts that launch an app at the end
  (install or deploy scripts included). Always pass `-t`.
- Check the UI by reading the PNG from `-s`, or drive it from inside the same ghostspawn run (Playwright/CDP,
  UI Automation, the app's own test API). Mouse/keyboard tools that act on the visible screen cannot reach it.
- Browsers need a fresh `--user-data-dir` (Edge: also `--inprivate`), or they open in the user's own browser.
- Prefer a real headless mode (Playwright, Puppeteer) where the tool has one.
- Running anything on the visible desktop requires asking the user first, naming the app and why.
  Project instructions that say "open the app" or "check the real window" do not count as that permission.
```

Instructions are advisory: a project's own instructions ("verify in the real window"), a script whose last step
launches the app, or a screen-control tool can still lead an agent past the rule. To enforce it mechanically, add a
`PreToolUse` hook (for example in Claude Code's `settings.json`) on the shell tools that returns *ask* or *deny* when
a command starts a known GUI executable without `ghostspawn`, and on screen-control tools.

## How it works

1. **Desktop.** `CreateDesktopW` creates a new desktop in the current window station (normally `WinSta0`). It is
   never switched to, so it never receives input and is never shown.
2. **Job object.** A job with `KILL_ON_JOB_CLOSE` and `DIE_ON_UNHANDLED_EXCEPTION`. If ghostspawn dies in any way,
   Task Manager and `TerminateProcess` included, the kernel closes the handle and kills every process in the job.
   No crash dialog can wait for a click that nobody can give.
3. **Process.** `CreateProcessW(CREATE_SUSPENDED)` with `lpDesktop = "WinSta0\GhostSpawn_<pid>_<guid>"`. The std handles are
   passed with `STARTF_USESTDHANDLES` and restricted with `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`, so no other
   ghostspawn handle leaks into the child tree.
4. **Assign, then resume.** `AssignProcessToJobObject` runs before `ResumeThread`, so the child can't start a
   grandchild outside the job. Children inherit both the job and the desktop.
5. **Wait and clean up.** ghostspawn waits for the process, the timeout or a console event. Then it takes the
   screenshot, terminates the job, waits until it is empty, restores the audio state, and closes the desktop.

**Screenshots.** A worker thread joins the hidden desktop (`SetThreadDesktop`) and lists its top-level windows in
Z-order. Each visible window is rendered with `PrintWindow(PW_RENDERFULLCONTENT)`, which also covers
DirectComposition, XAML and Chromium content. The windows are composited bottom to top into an opaque 24-bit PNG,
with a built-in encoder. Handled along the way:

- DPI-unaware windows are scaled like DWM scales them.
- The invisible resize borders are cropped (`DWMWA_EXTENDED_FRAME_BOUNDS`).
- The opaque black margins Chromium returns around rounded popups are keyed out.
- Cloaked, minimized and fully transparent windows are skipped, and so is Windows' input-language badge.

**Audio.** ghostspawn registers an `IAudioSessionNotification` on every active playback device and mutes a session as
soon as a process in the job creates it, before the stream starts. A 500 ms poll is the safety net. Windows'
volume mixer remembers mute per executable, so ghostspawn restores each app's original state after the kill. It
keeps a small journal in `%USERPROFILE%\.ghostspawn\` (`GHOSTSPAWN_HOME` overrides it) of the apps it has to unmute.
Your own copies of the same app, outside ghostspawn, keep their sound: a running copy is never touched, and a copy you
start while ghostspawn runs (which Windows would start muted, because it persists the mute a few seconds after it
changes) is unmuted once when its audio session is created. If you had muted the app yourself before, it stays muted.
A process of another ghostspawn run is not "your own copy": every run publishes its job in `%USERPROFILE%\.ghostspawn\runs\`
before its command starts, and parallel runs of the same app leave each other's processes alone.

**Parallel runs.** Each run has its own desktop (`GhostSpawn_<pid>_<guid>`) and job, so its windows and screenshot
never mix with another run's. The shared journals (`audio-journal.json`, `wpf-render.json`) are only read and
changed under a named mutex (an abandoned one is taken over; a run never writes without it), written to a temp file,
flushed and renamed into place, and a journal that does not parse is moved aside instead of blocking later runs.
Each entry names the ghostspawn that owns it (PID plus start time, so a reused PID is never mistaken for it), so a
run or watchdog only undoes its own changes. The same folder (`runs\`) is what the [tray icon](#tray-icon)
lists: next to each run's `.job` file, a `.info` file names its program, and the run waits on a named event
(`Local\GhostSpawn.Stop.<pid>.<start>`) that the icon's *Stop* sets.

**If ghostspawn is killed** (`TerminateProcess`, an agent's tool timeout), it cannot restore anything itself. So the
first time a run records something to undo (a muted app, or the WPF switch below), it starts a small watchdog:
a copy of itself (`ghostspawn --watchdog ...`), detached, with no console and no inherited handles, outside its job and
outside the caller's job (where that job allows breakaway). The watchdog holds the job's audio sessions (a session
disappears with its process unless someone holds it) and waits on ghostspawn's process handle, using no CPU. When
ghostspawn exits normally, ghostspawn lets the watchdog go before it restores the audio, so that ghostspawn itself holds
the sessions last. When ghostspawn was killed, the watchdog ends the job if it still runs (the app dies muted, so
nothing is heard), waits until the processes are gone, unmutes their sessions (see below), clears any persisted mute
in Windows' `Audio\PolicyConfig\PropertyStore` registry key, restores the WPF switch, cleans the journals and exits. The watchdog logs to `%USERPROFILE%\.ghostspawn\watchdog.log`;
`GHOSTSPAWN_NO_WATCHDOG=1` turns it off. If there is no watchdog, the next ghostspawn run repairs the leftovers.

**Where Windows keeps an app's mute, and what that means for a tree-kill.** A new audio session of an app starts with
the mute Windows remembers for that executable. Measured on Windows 11:

- *Older builds* keep it in the `PropertyStore` registry key (value `5` of the app's entry), written ~5 s after a
  change. ghostspawn keeps that value at "unmuted" while it runs, so even a kill of the whole tree (watchdog included)
  leaves the app unmuted.
- *Windows 11 build 26200 (measured December 2026)* keeps it in the audio service's memory instead, and nothing
  outside the service can change the remembered state. Value `5` is written with a mute only when the service first
  creates the app's entry (an exe it has never seen); ghostspawn clears it, and does not take its own write for the
  service's commit described next. A process that dies with its session muted
  is remembered as muted at once. An unmute of the expired session is kept only once the service has expired it, and
  reaches new sessions only at the service's next commit, which rewrites the app's `PropertyStore` entry. Releasing
  every reference to the session does not apply it reliably: with ghostspawn holding the last reference and releasing
  it right after the unmute (its watchdog let go first), 7 of 15 copies started right after ghostspawn still came up
  muted. So ghostspawn and the watchdog wait until the killed processes are gone and their sessions expired, unmute
  them, and wait for that commit before they exit: once ghostspawn (normal exit) or the watchdog (after a kill) has
  exited, a new copy of the app starts unmuted.
- **Exit wait:** on such a build, a run whose app opened an audio session takes **up to ~6 s longer to exit** while
  ghostspawn waits for that commit (often only milliseconds, when a commit was already due; the wait is capped at 8 s).
  Runs whose app never played audio (most GUI and WebView2 apps) exit without it. `-a` (no muting) skips it too.
- **Rapid restarts of one exe:** the service applies these changes asynchronously, ~5 s after each one, per
  executable path. When the same exe is muted, killed and restarted many times within seconds, a commit still due
  from an earlier run can land after a later one has started. `audio-test.ps1` therefore runs each section with its
  own copy of a small test app (`<section>_<guid>.exe`); measured that way, 10 of 10 suites passed every check, the
  post-kill checks included (with one shared `powershell.exe`, about 1 in 5 suites had failed).
- On those builds, a kill of the *entire* tree, watchdog included (a job that forbids breakaway), leaves no process
  that could unmute the app: a copy started right after it starts muted, until the next ghostspawn run of that app
  (which repairs it from the journal) or until you unmute it in the Volume mixer. This is a limit of Windows, not a
  race; `audio-test.ps1` reports that copy as `INFO` and asserts the repair.

The journal is not under `%LOCALAPPDATA%` on purpose: when ghostspawn runs inside an MSIX-packaged app, Windows
redirects files created there to a private per-package folder, and runs inside and outside the package would no
longer see each other's journal.

### Source layout

| File | Responsibility |
|---|---|
| `GhostSpawn/Program.cs` | Argument parsing and usage; maps exceptions to exit code 125 |
| `GhostSpawn/GhostSpawner.cs` | Orchestration, the console control handler, PATH/PATHEXT resolution and argument quoting |
| `GhostSpawn/Screenshot.cs` | Z-order composite of the hidden desktop and the PNG encoder |
| `GhostSpawn/WpfRendering.cs` | WPF software rendering for `--screenshot` runs (per-user switch, journal, crash repair) |
| `GhostSpawn/AudioMuter.cs` | Core Audio session muting, restore and journal |
| `GhostSpawn/Watchdog.cs` | Detached `--watchdog` helper that undoes a killed run's changes |
| `GhostSpawn/JournalStore.cs` | Mutex-guarded, atomic reads and writes of the shared journals |
| `GhostSpawn/InstanceCheck.cs` | The `already-running` and `likely-handoff` warnings |
| `GhostSpawn/ParallelRuns.cs` | Published jobs of active runs, so parallel runs tell each other's processes from the user's; the runs the tray icon lists and their stop, mute and unmute events |
| `GhostSpawn/TrayIcon.cs` | The on-demand `--tray` helper: notification-area icon, stop and audio requests, lifecycle |
| `GhostSpawn/TrayFlyout.cs` | The tray flyout: a Win32 popup with per-run icon, live timer, Mute/Unmute and Stop, and Stop all |
| `GhostSpawn/TrayIconArt.cs` | The tray glyph, drawn in code on the pixel grid at the small-icon size for the taskbar DPI, light or dark to match the taskbar |
| `GhostSpawn/Native/*.cs` | P/Invoke (`LibraryImport`) and source-generated COM interfaces for desktops, jobs, processes, GDI/DWM, WASAPI and the notification area |

## What GhostSpawn does not do

- **No "peek" and no "attach".** ghostspawn cannot show you its desktop for a moment or take over a window that is
  already open. `SwitchDesktop` swaps the whole screen, not one window, and your own desktop disappears while it is
  switched. Windows cannot move a window to another desktop: a window belongs to the desktop of the thread that
  created it, and a thread that has windows cannot change desktops. An "attach" mode would have to hide windows on
  your own desktop instead, which is brittle: apps show their windows again, dialogs and popups flash up, and a new
  window takes focus before anything can hide it.
- **Not a sandbox, and not for co-editing.** ghostspawn isolates the desktop (windows, focus, input) and the
  command's audio. It does not isolate files, the registry, accounts, the network or local ports, named pipes and
  mutexes, or the clipboard (shared by all desktops of a session). An app started next to your own copy of it can:
  - overwrite the same document, last write wins (a `.blend`, `.rbxl` or Office file open in both);
  - fight over a fixed local port or MCP bridge, or reuse yours;
  - act in your signed-in account;
  - hand off to your window (see [Known limitations](#known-limitations)).

  Opening a document only to look at it is safe as long as nothing saves it (autosave and recovery files count).
  Apps with an isolated profile switch (`--user-data-dir`, `-profile`, `--home`) are safe next to your copy, and so
  are apps that run as independent instances (test runners, your own builds).
- **The agent cannot hear the app.** Muting is done in the app's Windows audio session, and Windows applies that
  mute before any capture: measured on Windows 11 build 26200, a process-loopback capture
  (`ActivateAudioInterfaceAsync`, `VAD\Process_Loopback`) of a muted app, or of one at session volume 0, records
  digital silence. Windows has no silent output device of its own, so without a virtual audio driver there is no
  way to keep the sound off your speakers and still record it. An agent therefore cannot check a wrapped app's
  sound effects, music or audio bugs. `-a` makes the app audible, to you as well.

## Known limitations

- **Single-instance apps can escape.** If the app is already running on your visible desktop, what happens depends
  on how it finds its running instance (measured December 2026):
  - *Named pipe, socket, mutex or COM* (VS Code and other apps with their own IPC): these are shared by the whole
    session, so the new process hands its arguments to your instance and exits with `0`. The file opens in **your**
    window on your normal desktop, and ghostspawn reports success with nothing on its desktop.
  - *Window lookup* (`FindWindow`, which only sees the caller's desktop): Chromium browsers find no instance, then
    fail on the locked profile and exit (Edge: code `21`). Windows 11 Notepad opens a second, hidden window.

  Use the app's own profile switch (`--user-data-dir`, `-profile`, an app's `--home`) or close your copy first.
  ghostspawn prints an `already-running` [warning](#warnings) when another copy runs, and `likely-handoff` when the
  command then exits with `0` without showing a window.
  See [What GhostSpawn does not do](#what-ghostspawn-does-not-do).
- **Launcher stubs** exit right after starting the real app (Windows 11 `notepad.exe`, `cmd /c start ...`). Without
  `--wait-all`, ghostspawn treats that as the end of the command and kills the app.
- **MessageBox and system sounds are not muted.** Windows plays `MessageBox`, `MessageBeep` and event sounds through
  the shared *System Sounds* session, which belongs to no single process. Muting it would silence the whole system,
  so ghostspawn leaves it alone. Audio played for the app by a process outside the job is not muted either.
- **GPU-rendered windows other than WPF** may capture blank or stale. See below.
- **Console programs share ghostspawn's console.** Ctrl+C reaches both, and ghostspawn then terminates the job.
  TUIs that put the console in raw mode receive Ctrl+C as a keystroke instead.
- **Windows PowerShell 5.1 mangles arguments that contain `"`** when it calls any native exe. Use `cmd` or
  PowerShell 7.3+ for such arguments. In `.cmd`/`.bat` commands, `%`, `^` and `&` are still interpreted by `cmd`.
- **Desktop heap.** Each desktop uses session desktop heap. Hundreds of ghostspawn instances running at the same
  time can exhaust it.
- **DWM composition cannot be tested.** DWM composes only the active desktop, so whatever depends on the composed
  screen behaves differently on a hidden one: `BitBlt` from the screen DC captures nothing useful, and
  `SetWindowDisplayAffinity` (`WDA_MONITOR`, `WDA_EXCLUDEFROMCAPTURE`) has no composed output to exclude a window
  from. Test those on the visible desktop.
- **No input from outside.** A hidden desktop never receives input. Global `SendInput`, game-engine Raw Input, and
  UI-clicking scripts or screen-control tools running on your normal desktop cannot reach its windows. Drive the app
  through an in-app test API, or run the UI automation (Playwright/CDP, UI Automation) as part of the same
  `ghostspawn` invocation, so it lives on the hidden desktop too.
- **Parallel runs** of independent apps are fully isolated (own desktop, job, screenshot, audio state). Two limits
  remain: single-instance apps (Chrome or Edge without a separate `--user-data-dir`) still hand off to an instance
  that is already running, and the WPF `DisableHWAcceleration` switch is per user, so while any `-s` run is active
  every WPF app the user starts renders in software (the last `-s` run to finish restores it).

### WPF apps and GPU rendering

Hardware-rendered WPF (Direct3D 9) never delivers its frames to a window on a desktop that is not shown.
`PrintWindow`, `BitBlt` and even the app's own window DC return a blank client area, or a stale, partial frame
painted before the first Direct3D present. Software-rendered WPF captures exactly.

WPF has no per-process switch that an outside tool can set. It only has the per-user value
`HKCU\Software\Microsoft\Avalon.Graphics\DisableHWAcceleration`. For `--screenshot` runs, ghostspawn sets it to `1`
before the command starts and restores the original afterwards:

- The original value and the PIDs of the ghostspawn runs that need it are kept in `%USERPROFILE%\.ghostspawn\wpf-render.json`.
- Overlapping runs share it; the last one restores it.
- After a hard kill, the run's watchdog restores it (or else the next ghostspawn run).
- A value you already set to `1` is left alone.

Side effect: a WPF app you start yourself while a `--screenshot` run is active also renders in software, which
looks the same and uses a little more CPU. `--keep-gpu` turns this off.

Other apps that present Direct3D/OpenGL frames in the same way can show the same blank capture. With `--verbose`,
ghostspawn prints a hint when a window comes back as one flat colour.

## Tests

The scripts in `tests\` run on Windows PowerShell 5.1 or PowerShell 7. Each takes `-Exe <path>`, and the default
is the Release build. The exit code is the number of failed checks.

| Script | What it checks |
|---|---|
| `verify.ps1` | Notepad runs on the hidden desktop: no visible window, focus never taken, exit code 124, no process left |
| `signals-test.ps1` | Ctrl+Break exits with 130 and leaves nothing behind; a hard kill of ghostspawn still kills the tree |
| `screenshot-tests.ps1` | Exact colours from Edge; a MessageBox above its parent with no DPI bands; a screen-wide WPF window whose 5 columns and edge markers must all be present; restore and crash repair of the WPF switch (by the watchdog, and by the next run without one) |
| `audio-test.ps1` | Runs a small silent test app it compiles (`tests\fixtures\SilencePlayer.cs`), one uniquely named copy per section, removed afterwards with Windows' audio entries for it. The wrapped app is muted by the session notification, other apps are untouched, the mute is restored, `--allow-audio` works, the live mute/unmute events (also on an `--allow-audio` run), a session created seconds after start and audio from a child process are caught, a hard kill is repaired by the watchdog (a copy started once it has exited is unmuted) and by the next run when there is no watchdog, a tree-kill with and without a surviving watchdog (see "Where Windows keeps an app's mute"), and copies of the same exe outside ghostspawn (already open, started meanwhile, or muted by the user) keep their own mute state (`-SkipConcurrent` skips this ~1 min part). `-MessageBoxProbe` checks where MessageBox sounds go (it plays one sound) |
| `parallel-test.ps1` | Three `-s` WPF runs at once, each a window of its own colour: three distinct desktops, every PNG holds only its own window, `DisableHWAcceleration` stays set until the last run exits and is then restored. Three audio-muted runs of the same exe at once, one hard-killed: none unmutes another's app, the journal stays valid under concurrent reads with every live run's entry, and afterwards no entry, watchdog, temp file or published run is left and the app is unmuted |
| `instance-test.ps1` | The instance warnings, with a small test app (`tests\fixtures\InstanceProbe.cs`): a copy started outside ghostspawn gives `already-running` with its PID, and `likely-handoff` for a quick exit `0` without a window (not after a window, a non-zero exit, more than 10 s, or a timeout); `GHOSTSPAWN_NO_INSTANCE_WARNING=1` silences both; `powershell.exe` and `cmd.exe` never warn; two parallel runs of the same exe do not warn about each other |
| `tray-test.ps1` | The tray helper and stop events, with its own `GHOSTSPAWN_HOME` and, by default, on a hidden desktop of its own (no icon on your taskbar; `-Visible` uses the real one and checks the icon was added): three parallel runs start exactly one helper, which lists all three and exits after the last; back-to-back runs share it; a run's stop event ends the app with exit code `130` and a full cleanup (no process, journal entry, registry entry or watchdog left, WPF switch restored, the app starts unmuted afterwards); `--no-tray` and `GHOSTSPAWN_NO_TRAY=1` start no helper; a helper that cannot start neither fails nor delays the run; the flyout, driven through its real window by `tests\fixtures\TrayMenuProbe.cs` on the hidden desktop: one row per run with a live timer, an inert name/icon click, *Stop* stopping exactly that run, *Stop all* only with 2+ runs and stopping them all, Mute/Unmute switching the app's real audio session off and on with no journal entry left, and dismissal by Esc, a click outside, or a click on the icon (whose button-up or double-click does not reopen it) |
| `cross-env\cross-env-test.ps1` | Run from inside an MSIX-packaged app's shell. A ghostspawn inside and one outside the package share the audio journal and repair each other's leftovers (runs with `GHOSTSPAWN_NO_WATCHDOG=1`) |

```powershell
powershell -ExecutionPolicy Bypass -File tests\screenshot-tests.ps1
```

## License

GhostSpawn is licensed under the [Apache License, Version 2.0](LICENSE).
