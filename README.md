# GhostRun

**Run any command on an invisible Windows desktop. Think "Xvfb for Windows".**

```powershell
ghostrun -t 60 -- npm run test:e2e
```

Windows has no headless display. Every WinForms, WPF, Electron or non-headless browser window opens on your screen
and steals focus, whether it comes from a UI test, a build step that launches a GUI, or an **AI coding agent**
that runs your app to check its work. `ghostrun` gives the command its own private, never-shown desktop:

- **Hidden windows.** The command's windows, and those of every child process, open on the hidden desktop. They
  never appear on your screen and never take focus.
- **Same terminal.** stdin, stdout and stderr stay in your terminal, and the exit code is passed through.
- **No leftovers.** The whole process tree runs in a kill-on-close Job Object, so it dies when `ghostrun` exits,
  even if `ghostrun` itself is killed.
- **Screenshots.** `--screenshot` saves the hidden desktop as a PNG before the processes are killed, with exact
  colours. Every window is drawn in Z-order, dialogs on top.
- **Silent by default.** Audio from the command is muted, and the original mute state of each app is restored afterwards.

It is a single self-contained `.exe` (no .NET runtime needed) built from plain Win32 calls, with no NuGet dependencies.

## Quick start

Requirements: Windows 10 version 1703 or later (developed and tested on Windows 11). The release binaries are
self-contained, so no .NET runtime is needed.

### Option 1: download a release (recommended)

1. Download the zip for your machine from [GitHub Releases](https://github.com/KamilTahiri/GhostRun/releases/latest):
   `ghostrun-<version>-win-x64.zip` for Intel/AMD PCs, `ghostrun-<version>-win-arm64.zip` for Windows on ARM.
2. Optionally check it against `SHA256SUMS.txt` from the same release:
   `Get-FileHash .\ghostrun-*-win-x64.zip -Algorithm SHA256` must match the listed hash.
3. Extract `ghostrun.exe` to a folder on your `PATH`, or install it for the current user (no admin rights needed):

```powershell
$dir = "$env:LOCALAPPDATA\Programs\GhostRun"
New-Item -ItemType Directory -Force $dir | Out-Null
Expand-Archive .\ghostrun-*-win-x64.zip $dir -Force
$p = [Environment]::GetEnvironmentVariable('Path', 'User')
if (($p -split ';') -notcontains $dir) { [Environment]::SetEnvironmentVariable('Path', "$p;$dir", 'User') }
```

Open a new terminal and run `ghostrun --help`.

> **The binary is not code-signed.** Windows Defender SmartScreen may show "Windows protected your PC" the first
> time you run it (choose *More info → Run anyway*). Files downloaded in a browser can also be unblocked with
> `Unblock-File .\ghostrun.exe`. If you'd rather not trust a prebuilt binary, compare it with `SHA256SUMS.txt`
> or build it yourself (option 2).

### Option 2: build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/KamilTahiri/GhostRun.git
cd GhostRun\GhostRun
dotnet publish -c Release -o ..\publish                      # x64:   ..\publish\ghostrun.exe (~11 MB)
dotnet publish -c Release -r win-arm64 -o ..\publish-arm64   # ARM64: native build for Windows on ARM
```

The x64 build also runs on ARM64 Windows 11 under emulation; the `win-arm64` build is native. Copy
`publish\ghostrun.exe` to a folder on your `PATH` (for example the `$dir` above).

## Usage

```
ghostrun [options] -- <command> [args...]
```

| Option | Description |
|---|---|
| `-t`, `--timeout <sec>` | Kill the whole process tree after `<sec>` seconds (exit code `124`). Always set one for apps that do not exit on their own. |
| `-w`, `--wait-all` | Wait until every process in the tree has exited, not just the main one. Needed for launcher stubs (Windows 11 `notepad.exe`) and `cmd /c start app.exe`. |
| `-s`, `--screenshot <png>` | Just before the processes are killed, save the hidden desktop as a PNG: every visible window, composited in Z-order. |
| `-g`, `--keep-gpu` | With `--screenshot`: leave WPF hardware rendering on (see [WPF apps](#wpf-apps-and-gpu-rendering)). |
| `-a`, `--allow-audio` | Do not mute the command's audio (muted by default). |
| `-v`, `--verbose` | Log the Win32 calls, desktop name, PIDs, windows on the hidden desktop, audio and cleanup steps to stderr. |
| `-d`, `--desktop <name>` | Desktop name (default `GhostRun_<pid>_<guid>`, unique per run); an existing desktop with that name is reused, so parallel runs must not pass the same name. |
| `-h`, `--help` | Show help. |

If you leave out `--`, the first argument that is not an option starts the command.

**Exit codes**

| Code | Meaning |
|---|---|
| *n* | The command's own exit code |
| `124` | `--timeout` reached |
| `130` | Ctrl+C, Ctrl+Break or the console window was closed |
| `125` | ghostrun itself failed (bad arguments, a Win32 error) |

### Examples

```powershell
# Run a test suite that opens windows, without them ever showing up
ghostrun -t 300 -- dotnet test

# npm scripts (.cmd shims are resolved through PATH/PATHEXT)
ghostrun -t 120 -- npm run test:e2e

# Start a GUI app for 10 seconds and capture what it shows
ghostrun -t 10 -w -s app.png -- .\bin\Debug\MyApp.exe

# A launcher stub: wait for the real app, not just the stub
ghostrun -t 5 -w -s notepad.png -- notepad.exe

# See exactly what happens
ghostrun -v -t 5 -- notepad.exe
```

**Browsers** need a fresh, temporary profile. Otherwise Chrome or Edge hands the request to the browser you already
have open, and the page opens on your visible desktop:

```powershell
ghostrun -t 15 -w -s page.png -- msedge --user-data-dir=$env:TEMP\gr-edge --no-first-run --no-default-browser-check https://example.com
```

Add `--inprivate` (Edge) when you check page colours. Even a fresh Edge profile signs in with the Windows account and
shows a "sync" dialog that dims the page. Chrome works the same way, without `--inprivate`. Delete the profile folder afterwards.

## Using with AI coding agents

An agent that runs your app to check its work opens windows over yours, takes focus, and can leave a forgotten app
running. Put a rule like this at the **top** of the agent's instructions (`CLAUDE.md`, `AGENTS.md`, Cursor rules):

```markdown
## GUI launches: use ghostrun (mandatory)
- Every command that opens a window runs as `ghostrun -t <sec> [-w] [-s shot.png] -- <command>`: GUI apps,
  Electron/WinForms/WPF apps, non-headless browsers, UI tests, and scripts that launch an app at the end
  (install or deploy scripts included). Always pass `-t`.
- Check the UI by reading the PNG from `-s`, or drive it from inside the same ghostrun run (Playwright/CDP,
  UI Automation, the app's own test API). Mouse/keyboard tools that act on the visible screen cannot reach it.
- Browsers need a fresh `--user-data-dir` (Edge: also `--inprivate`), or they open in the user's own browser.
- Prefer a real headless mode (Playwright, Puppeteer) where the tool has one.
- Running anything on the visible desktop requires asking the user first, naming the app and why.
  Project instructions that say "open the app" or "check the real window" do not count as that permission.
```

Instructions are advisory: a project's own instructions ("verify in the real window"), a script whose last step
launches the app, or a screen-control tool can still lead an agent past the rule. To enforce it mechanically, add a
`PreToolUse` hook (for example in Claude Code's `settings.json`) on the shell tools that returns *ask* or *deny* when
a command starts a known GUI executable without `ghostrun`, and on screen-control tools.

## How it works

1. **Desktop.** `CreateDesktopW` creates a new desktop in the current window station (normally `WinSta0`). It is
   never switched to, so it never receives input and is never shown.
2. **Job object.** A job with `KILL_ON_JOB_CLOSE` and `DIE_ON_UNHANDLED_EXCEPTION`. If ghostrun dies in any way,
   Task Manager and `TerminateProcess` included, the kernel closes the handle and kills every process in the job.
   No crash dialog can wait for a click that nobody can give.
3. **Process.** `CreateProcessW(CREATE_SUSPENDED)` with `lpDesktop = "WinSta0\GhostRun_<pid>_<guid>"`. The std handles are
   passed with `STARTF_USESTDHANDLES` and restricted with `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`, so no other
   ghostrun handle leaks into the child tree.
4. **Assign, then resume.** `AssignProcessToJobObject` runs before `ResumeThread`, so the child can't start a
   grandchild outside the job. Children inherit both the job and the desktop.
5. **Wait and clean up.** ghostrun waits for the process, the timeout or a console event. Then it takes the
   screenshot, terminates the job, waits until it is empty, restores the audio state, and closes the desktop.

**Screenshots.** A worker thread joins the hidden desktop (`SetThreadDesktop`) and lists its top-level windows in
Z-order. Each visible window is rendered with `PrintWindow(PW_RENDERFULLCONTENT)`, which also covers
DirectComposition, XAML and Chromium content. The windows are composited bottom to top into an opaque 24-bit PNG,
with a built-in encoder. Handled along the way:

- DPI-unaware windows are scaled like DWM scales them.
- The invisible resize borders are cropped (`DWMWA_EXTENDED_FRAME_BOUNDS`).
- The opaque black margins Chromium returns around rounded popups are keyed out.
- Cloaked, minimized and fully transparent windows are skipped, and so is Windows' input-language badge.

**Audio.** ghostrun registers an `IAudioSessionNotification` on every active playback device and mutes a session as
soon as a process in the job creates it, before the stream starts. A 500 ms poll is the safety net. Windows'
volume mixer remembers mute per executable, so ghostrun restores each app's original state after the kill. It
keeps a small journal in `%USERPROFILE%\.ghostrun\` (`GHOSTRUN_HOME` overrides it) of the apps it has to unmute.
Your own copies of the same app, outside ghostrun, keep their sound: a running copy is never touched, and a copy you
start while ghostrun runs (which Windows would start muted, because it persists the mute a few seconds after it
changes) is unmuted once when its audio session is created. If you had muted the app yourself before, it stays muted.
A process of another ghostrun run is not "your own copy": every run publishes its job in `%USERPROFILE%\.ghostrun\runs\`
before its command starts, and parallel runs of the same app leave each other's processes alone.

**Parallel runs.** Each run has its own desktop (`GhostRun_<pid>_<guid>`) and job, so its windows and screenshot
never mix with another run's. The shared journals (`audio-journal.json`, `wpf-render.json`) are only read and
changed under a named mutex (an abandoned one is taken over; a run never writes without it), written to a temp file,
flushed and renamed into place, and a journal that does not parse is moved aside instead of blocking later runs.
Each entry names the ghostrun that owns it (PID plus start time, so a reused PID is never mistaken for it), so a
run or watchdog only undoes its own changes.

**If ghostrun is killed** (`TerminateProcess`, an agent's tool timeout), it cannot restore anything itself. So the
first time a run records something to undo (a muted app, or the WPF switch below), it starts a small watchdog:
a copy of itself (`ghostrun --watchdog ...`), detached, with no console and no inherited handles, outside its job and
outside the caller's job (where that job allows breakaway). The watchdog holds the job's audio sessions (a session
disappears with its process unless someone holds it) and waits on ghostrun's process handle, using no CPU. When
ghostrun exits normally, ghostrun lets the watchdog go before it restores the audio, so that ghostrun itself holds
the sessions last. When ghostrun was killed, the watchdog ends the job if it still runs (the app dies muted, so
nothing is heard), waits until the processes are gone, unmutes their sessions (see below), clears any persisted mute
in Windows' `Audio\PolicyConfig\PropertyStore` registry key, restores the WPF switch, cleans the journals and exits. The watchdog logs to `%USERPROFILE%\.ghostrun\watchdog.log`;
`GHOSTRUN_NO_WATCHDOG=1` turns it off. If there is no watchdog, the next ghostrun run repairs the leftovers.

**Where Windows keeps an app's mute, and what that means for a tree-kill.** A new audio session of an app starts with
the mute Windows remembers for that executable. Measured on Windows 11:

- *Older builds* keep it in the `PropertyStore` registry key (value `5` of the app's entry), written ~5 s after a
  change. ghostrun keeps that value at "unmuted" while it runs, so even a kill of the whole tree (watchdog included)
  leaves the app unmuted.
- *Windows 11 build 26200 (measured December 2026)* keeps it in the audio service's memory instead, and nothing
  outside the service can change the remembered state. Value `5` is written with a mute only when the service first
  creates the app's entry (an exe it has never seen); ghostrun clears it, and does not take its own write for the
  service's commit described next. A process that dies with its session muted
  is remembered as muted at once. An unmute of the expired session is kept only once the service has expired it, and
  reaches new sessions only at the service's next commit, which rewrites the app's `PropertyStore` entry. Releasing
  every reference to the session does not apply it reliably: with ghostrun holding the last reference and releasing
  it right after the unmute (its watchdog let go first), 7 of 15 copies started right after ghostrun still came up
  muted. So ghostrun and the watchdog wait until the killed processes are gone and their sessions expired, unmute
  them, and wait for that commit before they exit: once ghostrun (normal exit) or the watchdog (after a kill) has
  exited, a new copy of the app starts unmuted.
- **Exit wait:** on such a build, a run whose app opened an audio session takes **up to ~6 s longer to exit** while
  ghostrun waits for that commit (often only milliseconds, when a commit was already due; the wait is capped at 8 s).
  Runs whose app never played audio (most GUI and WebView2 apps) exit without it. `-a` (no muting) skips it too.
- **Rapid restarts of one exe:** the service applies these changes asynchronously, ~5 s after each one, per
  executable path. When the same exe is muted, killed and restarted many times within seconds, a commit still due
  from an earlier run can land after a later one has started. `audio-test.ps1` therefore runs each section with its
  own copy of a small test app (`<section>_<guid>.exe`); measured that way, 10 of 10 suites passed every check, the
  post-kill checks included (with one shared `powershell.exe`, about 1 in 5 suites had failed).
- On those builds, a kill of the *entire* tree, watchdog included (a job that forbids breakaway), leaves no process
  that could unmute the app: a copy started right after it starts muted, until the next ghostrun run of that app
  (which repairs it from the journal) or until you unmute it in the Volume mixer. This is a limit of Windows, not a
  race; `audio-test.ps1` reports that copy as `INFO` and asserts the repair.

The journal is not under `%LOCALAPPDATA%` on purpose: when ghostrun runs inside an MSIX-packaged app, Windows
redirects files created there to a private per-package folder, and runs inside and outside the package would no
longer see each other's journal.

### Source layout

| File | Responsibility |
|---|---|
| `GhostRun/Program.cs` | Argument parsing and usage; maps exceptions to exit code 125 |
| `GhostRun/GhostRunner.cs` | Orchestration, the console control handler, PATH/PATHEXT resolution and argument quoting |
| `GhostRun/Screenshot.cs` | Z-order composite of the hidden desktop and the PNG encoder |
| `GhostRun/WpfRendering.cs` | WPF software rendering for `--screenshot` runs (per-user switch, journal, crash repair) |
| `GhostRun/AudioMuter.cs` | Core Audio session muting, restore and journal |
| `GhostRun/Watchdog.cs` | Detached `--watchdog` helper that undoes a killed run's changes |
| `GhostRun/JournalStore.cs` | Mutex-guarded, atomic reads and writes of the shared journals |
| `GhostRun/ParallelRuns.cs` | Published jobs of active runs, so parallel runs tell each other's processes from the user's |
| `GhostRun/Native/*.cs` | P/Invoke (`LibraryImport`) and source-generated COM interfaces for desktops, jobs, processes, GDI/DWM and WASAPI |

## Known limitations

- **Single-instance apps can escape.** If an app is already running on your visible desktop, the new process may
  hand its arguments to that instance and exit. The window then opens on your normal desktop. This happens with
  Chrome or Edge on an open profile, VS Code, and Windows 11 Notepad. For browsers, use a separate
  `--user-data-dir`. For other apps, close the visible instance first.
- **Launcher stubs** exit right after starting the real app (Windows 11 `notepad.exe`, `cmd /c start ...`). Without
  `--wait-all`, ghostrun treats that as the end of the command and kills the app.
- **MessageBox and system sounds are not muted.** Windows plays `MessageBox`, `MessageBeep` and event sounds through
  the shared *System Sounds* session, which belongs to no single process. Muting it would silence the whole system,
  so ghostrun leaves it alone. Audio played for the app by a process outside the job is not muted either.
- **GPU-rendered windows other than WPF** may capture blank or stale. See below.
- **Console programs share ghostrun's console.** Ctrl+C reaches both, and ghostrun then terminates the job.
  TUIs that put the console in raw mode receive Ctrl+C as a keystroke instead.
- **Windows PowerShell 5.1 mangles arguments that contain `"`** when it calls any native exe. Use `cmd` or
  PowerShell 7.3+ for such arguments. In `.cmd`/`.bat` commands, `%`, `^` and `&` are still interpreted by `cmd`.
- **Desktop heap.** Each desktop uses session desktop heap. Hundreds of ghostrun instances running at the same
  time can exhaust it.
- **DWM composition cannot be tested.** DWM composes only the active desktop, so whatever depends on the composed
  screen behaves differently on a hidden one: `BitBlt` from the screen DC captures nothing useful, and
  `SetWindowDisplayAffinity` (`WDA_MONITOR`, `WDA_EXCLUDEFROMCAPTURE`) has no composed output to exclude a window
  from. Test those on the visible desktop.
- **No input from outside.** A hidden desktop never receives input. Global `SendInput`, game-engine Raw Input, and
  UI-clicking scripts or screen-control tools running on your normal desktop cannot reach its windows. Drive the app
  through an in-app test API, or run the UI automation (Playwright/CDP, UI Automation) as part of the same
  `ghostrun` invocation, so it lives on the hidden desktop too.
- **Parallel runs** of independent apps are fully isolated (own desktop, job, screenshot, audio state). Two limits
  remain: single-instance apps (Chrome or Edge without a separate `--user-data-dir`) still hand off to an instance
  that is already running, and the WPF `DisableHWAcceleration` switch is per user, so while any `-s` run is active
  every WPF app the user starts renders in software (the last `-s` run to finish restores it).

### WPF apps and GPU rendering

Hardware-rendered WPF (Direct3D 9) never delivers its frames to a window on a desktop that is not shown.
`PrintWindow`, `BitBlt` and even the app's own window DC return a blank client area, or a stale, partial frame
painted before the first Direct3D present. Software-rendered WPF captures exactly.

WPF has no per-process switch that an outside tool can set. It only has the per-user value
`HKCU\Software\Microsoft\Avalon.Graphics\DisableHWAcceleration`. For `--screenshot` runs, ghostrun sets it to `1`
before the command starts and restores the original afterwards:

- The original value and the PIDs of the ghostrun runs that need it are kept in `%USERPROFILE%\.ghostrun\wpf-render.json`.
- Overlapping runs share it; the last one restores it.
- After a hard kill, the run's watchdog restores it (or else the next ghostrun run).
- A value you already set to `1` is left alone.

Side effect: a WPF app you start yourself while a `--screenshot` run is active also renders in software, which
looks the same and uses a little more CPU. `--keep-gpu` turns this off.

Other apps that present Direct3D/OpenGL frames in the same way can show the same blank capture. With `--verbose`,
ghostrun prints a hint when a window comes back as one flat colour.

## Tests

The scripts in `tests\` run on Windows PowerShell 5.1 or PowerShell 7. Each takes `-Exe <path>`, and the default
is the Release build. The exit code is the number of failed checks.

| Script | What it checks |
|---|---|
| `verify.ps1` | Notepad runs on the hidden desktop: no visible window, focus never taken, exit code 124, no process left |
| `signals-test.ps1` | Ctrl+Break exits with 130 and leaves nothing behind; a hard kill of ghostrun still kills the tree |
| `screenshot-tests.ps1` | Exact colours from Edge; a MessageBox above its parent with no DPI bands; a screen-wide WPF window whose 5 columns and edge markers must all be present; restore and crash repair of the WPF switch (by the watchdog, and by the next run without one) |
| `audio-test.ps1` | Runs a small silent test app it compiles (`tests\fixtures\SilencePlayer.cs`), one uniquely named copy per section, removed afterwards with Windows' audio entries for it. The wrapped app is muted by the session notification, other apps are untouched, the mute is restored, `--allow-audio` works, a hard kill is repaired by the watchdog (a copy started once it has exited is unmuted) and by the next run when there is no watchdog, a tree-kill with and without a surviving watchdog (see "Where Windows keeps an app's mute"), and copies of the same exe outside ghostrun (already open, started meanwhile, or muted by the user) keep their own mute state (`-SkipConcurrent` skips this ~1 min part). `-MessageBoxProbe` checks where MessageBox sounds go (it plays one sound) |
| `parallel-test.ps1` | Three `-s` WPF runs at once, each a window of its own colour: three distinct desktops, every PNG holds only its own window, `DisableHWAcceleration` stays set until the last run exits and is then restored. Three audio-muted runs of the same exe at once, one hard-killed: none unmutes another's app, the journal stays valid under concurrent reads with every live run's entry, and afterwards no entry, watchdog, temp file or published run is left and the app is unmuted |
| `cross-env\cross-env-test.ps1` | Run from inside an MSIX-packaged app's shell. A ghostrun inside and one outside the package share the audio journal and repair each other's leftovers (runs with `GHOSTRUN_NO_WATCHDOG=1`) |

```powershell
powershell -ExecutionPolicy Bypass -File tests\screenshot-tests.ps1
```

## License

GhostRun is licensed under the [Apache License, Version 2.0](LICENSE).
