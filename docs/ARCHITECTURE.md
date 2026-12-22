# How GhostSpawn works

Internals: the run lifecycle, screenshots, audio muting and its repair, parallel runs, and the source layout. The
user-facing behaviour is in [USAGE.md](USAGE.md); the limits that follow from this design are in
[LIMITATIONS.md](LIMITATIONS.md).

## Run lifecycle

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

## Screenshots

A worker thread joins the hidden desktop (`SetThreadDesktop`) and lists its top-level windows in
Z-order. Each visible window is rendered with `PrintWindow(PW_RENDERFULLCONTENT)`, which also covers
DirectComposition, XAML and Chromium content. The windows are composited bottom to top into an opaque 24-bit PNG,
with a built-in encoder. Handled along the way:

- DPI-unaware windows are scaled like DWM scales them.
- The invisible resize borders are cropped (`DWMWA_EXTENDED_FRAME_BOUNDS`).
- The opaque black margins Chromium returns around rounded popups are keyed out.
- Cloaked, minimized and fully transparent windows are skipped, and so is Windows' input-language badge.

Why WPF needs software rendering for this is in [LIMITATIONS.md](LIMITATIONS.md#wpf-apps-and-gpu-rendering).

## Audio

ghostspawn registers an `IAudioSessionNotification` on every active playback device and mutes a session as
soon as a process in the job creates it, before the stream starts. A 500 ms poll is the safety net. Windows'
volume mixer remembers mute per executable, so ghostspawn restores each app's original state after the kill. It
keeps a small journal in `%USERPROFILE%\.ghostspawn\` (`GHOSTSPAWN_HOME` overrides it) of the apps it has to unmute.
Your own copies of the same app, outside ghostspawn, keep their sound: a running copy is never touched, and a copy you
start while ghostspawn runs (which Windows would start muted, because it persists the mute a few seconds after it
changes) is unmuted once when its audio session is created. If you had muted the app yourself before, it stays muted.
A process of another ghostspawn run is not "your own copy": every run publishes its job in `%USERPROFILE%\.ghostspawn\runs\`
before its command starts, and parallel runs of the same app leave each other's processes alone.

The journal is not under `%LOCALAPPDATA%` on purpose: when ghostspawn runs inside an MSIX-packaged app, Windows
redirects files created there to a private per-package folder, and runs inside and outside the package would no
longer see each other's journal.

## Parallel runs

Each run has its own desktop (`GhostSpawn_<pid>_<guid>`) and job, so its windows and screenshot
never mix with another run's. The shared journals (`audio-journal.json`, `wpf-render.json`) are only read and
changed under a named mutex (an abandoned one is taken over; a run never writes without it), written to a temp file,
flushed and renamed into place, and a journal that does not parse is moved aside instead of blocking later runs.
Each entry names the ghostspawn that owns it (PID plus start time, so a reused PID is never mistaken for it), so a
run or watchdog only undoes its own changes. The same folder (`runs\`) is what the [tray icon](USAGE.md#tray-icon)
lists: next to each run's `.job` file, a `.info` file names its program, and the run waits on a named event
(`Local\GhostSpawn.Stop.<pid>.<start>`) that the icon's *Stop* sets.

## If ghostspawn is killed

`TerminateProcess` or an agent's tool timeout leaves ghostspawn no chance to restore anything itself. So the
first time a run records something to undo (a muted app, or the [WPF switch](LIMITATIONS.md#wpf-apps-and-gpu-rendering)),
it starts a small watchdog for it:
a copy of itself (`ghostspawn --watchdog ...`), detached, with no console and no inherited handles. There is one per kind,
because they must live in different places:

- Both start with `CREATE_BREAKAWAY_FROM_JOB`, through a stub (`ghostspawn --start-detached ...`) that starts the watchdog
  and exits at once. Agents stop a command by killing all of it, by job or by parent pid (`taskkill /T`): breakaway leaves
  the job, and with the stub gone no parent link leads to the watchdog.
- Only where the caller's job forbids breakaway (some agent sandboxes), the **audio watchdog** is started as a child of the
  user's Explorer instead (`PROC_THREAD_ATTRIBUTE_PARENT_PROCESS`), because a watchdog that dies too leaves the app muted.
  Security products may look at a process that picks another parent, so ordinary shells and CI never get there. Asking
  Explorer through Shell COM (`IShellDispatch2.ShellExecute`) was measured as an alternative: it loses the environment
  (`GHOSTSPAWN_HOME`), returns neither a pid nor an error, and is slower. If Explorer cannot be used (ghostspawn is
  elevated, or no Explorer runs in the session), the watchdog stays in the caller's job.
- The **WPF watchdog** never uses Explorer. The WPF switch is a registry value, and a ghostspawn started inside a
  packaged app (e.g. the Claude desktop app) reads and writes the package's private copy of `HKCU`, which a process
  under Explorer does not see. If it dies with the tree, the next run repairs the switch.

The audio watchdog holds the job's audio sessions (a session
disappears with its process unless someone holds it) and waits on ghostspawn's process handle, using no CPU. When
ghostspawn exits normally, it unmutes the sessions and then makes the watchdog let go of them, so that ghostspawn itself holds
the sessions last; the watchdog leaves once ghostspawn has exited. When ghostspawn was killed, the watchdog ends the job if it still runs (the app dies muted, so
nothing is heard), waits until the processes are gone, unmutes their sessions (see below), clears any persisted mute
in Windows' `Audio\PolicyConfig\PropertyStore` registry key, cleans the journal and exits. The watchdogs log to `%USERPROFILE%\.ghostspawn\watchdog.log`;
`GHOSTSPAWN_NO_WATCHDOG=1` turns them off. If there is no watchdog, the next ghostspawn run repairs the leftovers.

### Where Windows keeps an app's mute

A new audio session of an app starts with the mute Windows remembers for that executable, and that decides what a
tree-kill leaves behind. Measured on Windows 11:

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
- On those builds, a kill that also takes the watchdog (only possible where it had to stay in one of the caller's jobs, see above)
  leaves no process that could unmute the app: a copy started right after it starts muted, until the next ghostspawn run of that app
  (which repairs it from the journal) or until you unmute it in the Volume mixer. This is a limit of Windows, not a
  race; `audio-test.ps1` reports that copy as `INFO` and asserts the repair.

## Source layout

| File | Responsibility |
|---|---|
| `GhostSpawn/Program.cs` | Argument parsing and usage; maps exceptions to exit code 125 |
| `GhostSpawn/GhostSpawner.cs` | Orchestration, the console control handler, PATH/PATHEXT resolution and argument quoting |
| `GhostSpawn/Screenshot.cs` | Z-order composite of the hidden desktop and the PNG encoder |
| `GhostSpawn/WpfRendering.cs` | WPF software rendering for `--screenshot` runs (per-user switch, journal, crash repair) |
| `GhostSpawn/AudioMuter.cs` | Core Audio session muting, restore and journal |
| `GhostSpawn/PersistedMute.cs` | Reads and clears the per-app mute Windows persists in the `PropertyStore` registry key |
| `GhostSpawn/Watchdog.cs` | Detached `--watchdog` helper that undoes a killed run's changes |
| `GhostSpawn/JournalStore.cs` | Mutex-guarded, atomic reads and writes of the shared journals |
| `GhostSpawn/InstanceCheck.cs` | The `already-running` and `likely-handoff` warnings |
| `GhostSpawn/ParallelRuns.cs` | Published jobs of active runs, so parallel runs tell each other's processes from the user's; the runs the tray icon lists and their stop, mute and unmute events |
| `GhostSpawn/TrayIcon.cs` | The on-demand `--tray` helper: notification-area icon, stop and audio requests, lifecycle |
| `GhostSpawn/TrayFlyout.cs` | The tray flyout: a Win32 popup with per-run icon, live timer, Mute/Unmute and Stop, and Stop all |
| `GhostSpawn/TrayIconArt.cs` | The tray glyph, drawn in code on the pixel grid at the small-icon size for the taskbar DPI, light or dark to match the taskbar |
| `GhostSpawn/Native/*.cs` | P/Invoke (`LibraryImport`) and source-generated COM interfaces for desktops, jobs, processes, GDI/DWM, WASAPI and the notification area |
