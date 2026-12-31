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
   ghostspawn handle leaks into the child tree. With [`--software-render`](USAGE.md#software-rendering), only this
   call receives a modified Unicode environment block. The launcher, tray helper and watchdogs keep their own
   environment. All other launches use normal inheritance.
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
run or watchdog only undoes its own changes. Audio entries also carry a generation: the newest run that muted an app, or
one that still runs, is the one that unmutes it, and an older run or its watchdog steps back
(see [Until the unmute is in effect](#until-the-unmute-is-in-effect)). The same folder (`runs\`) is what the [tray icon](USAGE.md#tray-icon)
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
- The **audio watchdog** is started as a child of the user's Explorer instead (`PROC_THREAD_ATTRIBUTE_PARENT_PROCESS`)
  in two cases: where the caller's job forbids breakaway (some agent sandboxes), because a watchdog that dies too leaves
  the app muted; and where ghostspawn itself runs inside a packaged app's container (an agent in the Claude desktop
  app), because only a process outside of it can change the mute Windows remembers
  ([details](#where-windows-keeps-an-apps-mute)). Security products may look at a process that picks another parent, so
  ordinary shells and CI never get there. Asking Explorer through Shell COM (`IShellDispatch2.ShellExecute`) was
  measured as an alternative: it loses the environment (`GHOSTSPAWN_HOME`), returns neither a pid nor an error, and is
  slower. If Explorer cannot be used (ghostspawn is elevated, or no Explorer runs in the session), the watchdog stays in
  the caller's job.
- The **WPF watchdog** never uses Explorer. The WPF switch is a registry value, and a ghostspawn started inside a
  packaged app (e.g. the Claude desktop app) reads and writes the package's private copy of `HKCU`, which a process
  under Explorer does not see. If it dies with the tree, the next run repairs the switch.

The audio watchdog holds the job's audio sessions (a session disappears with its process unless someone holds it) and
waits on ghostspawn's process handle, using no CPU. When ghostspawn exits normally, it unmutes the sessions and then makes
the watchdog let go of them, so that ghostspawn itself holds the sessions last; the watchdog leaves once ghostspawn has
exited. When ghostspawn was killed, the watchdog first unmutes the copies of the app you opened around or after the kill
(judged by the time of the kill, because on a busy machine the watchdog can be seconds late). It ends the job if it still
runs (the app dies muted, so nothing is heard), waits until the processes are gone, unmutes their sessions, stays until
that is in effect, takes the app out of the journal and exits. If the kill came before the watchdog was ready, no session
is left to unmute: it then clears the remembered mute itself and waits 6.5 s for a late write of the audio service. All
of this normally takes 5 to 7 s, and never more than about 35 s. The watchdogs log to `%USERPROFILE%\.ghostspawn\watchdog.log`; `GHOSTSPAWN_NO_WATCHDOG=1`
turns them off. If there is no watchdog, the next ghostspawn run repairs the leftovers.

### Where Windows keeps an app's mute

A new audio session of an app starts with the mute Windows remembers for that executable: value `5` of the app's entry in
the `HKCU\...\Audio\PolicyConfig\PropertyStore` registry key, as it is at that moment. Measured on Windows 11 build 26200
(December 2026):

- The audio service writes a changed mute there ~5 s after the change, and at once when a process dies with its session
  muted. An unmute of a dead process's session therefore takes effect ~5 s later (now and then within milliseconds).
- There is one entry per executable **and per playback device**. ghostspawn watches every active device, so all of them are
  covered.
- ghostspawn also sets the value to "unmuted" itself, while it runs and before it restores. In a normal shell that takes
  effect at once, so even a kill of the whole tree (watchdog included) leaves the app unmuted.
- Inside a packaged app (an agent in the Claude desktop app) that write ends up in the package's private copy of `HKCU`.
  Windows never sees it, and it hides the value the audio service writes; only the time of that write stays visible. Up to
  0.4.3 the real value therefore stayed "muted" during the run: your own copy started muted and was only unmuted because
  ghostspawn reacted to its session. Now the watchdog, which runs outside the container, keeps the real value at "unmuted"
  for the apps in the run's journal entry.
- The usual checks do not tell a process that it is in such a container: `GetCurrentPackageFullName` reports no package,
  and registry key names look normal. So ghostspawn creates a temporary file in `%LOCALAPPDATA%` and asks for its final path,
  which inside a container points to the package's `LocalCache` folder.
- If no watchdog can run outside the container (`GHOSTSPAWN_NO_WATCHDOG=1`, or no usable Explorer), a kill can leave the app
  muted until the next ghostspawn run of that app repairs it from the journal, or until you unmute it in the
  Volume mixer. `audio-test.ps1` reports a copy started before that repair as `INFO` and asserts the repair.

### Until the unmute is in effect

A copy of the app that starts in those ~5 s still starts muted. So neither ghostspawn (normal exit) nor the watchdog
(after a kill) is done before the unmute is in effect. Once it has exited, a new copy of the app starts unmuted.

- **Proof, not a fixed wait.** They wait for the audio service's own write to the app's entry after the unmute. The
  registry's last-write time shows it even where the value is hidden, and ghostspawn's own writes are told apart by their
  time. In 60 trials without ghostspawn, every copy started before that write was muted and every one after it was not. A
  write in the first second could still be the record of the process's death, so it only counts after the full window
  (6.5 s). If no write shows up at all, the wait ends after 8 s (watchdog: 12 s).
- **The app stays in the journal until then.** A run that starts the app meanwhile finds it muted, sees that the mute is
  ghostspawn's and not yours, and adds its own, newer entry. The older run or watchdog notices at its next look (every
  250 ms), removes only its own entry and stops. The entry changes hands in one step under the journal's mutex. For
  another 5 s after an app has left the journal, a mute found on it still counts as ghostspawn's.
- **Your own copies are unmuted at once.** Whoever is waiting keeps watching for new sessions and unmutes one of the app
  that starts muted, once, unless its process belongs to a ghostspawn job. A mute you set after that is yours: it stays.
  Every session that was not there when ghostspawn first looked at the device counts as new, whether a notification or a
  poll found it first. Up to 0.4.3 a copy found by a poll was taken for one you had muted yourself.
- **Exit wait:** a run whose app opened an audio session therefore takes ~5 s longer to exit. Runs whose app never played
  audio (most GUI and WebView2 apps) exit without it, and so do `-a` runs, runs you unmuted from the tray icon a while
  ago, and runs whose app another run still mutes.

`audio-test.ps1` runs each section with its own copy of a small test app (`<section>_<guid>.exe`), because Windows
remembers the mute per executable path. `own-copy-test.ps1` covers your own copy: opened during a run, after each kind
of kill, and on every playback device, from inside and outside a container.

## Source layout

| File | Responsibility |
|---|---|
| `GhostSpawn/Program.cs` | Argument parsing and usage; maps exceptions to exit code 125 |
| `GhostSpawn/GhostSpawner.cs` | Orchestration, the console control handler, PATH/PATHEXT resolution and argument quoting |
| `GhostSpawn/Screenshot.cs` | Z-order composite of the hidden desktop and the PNG encoder |
| `GhostSpawn/SoftwareRendering.cs` | Child environment and browser switch merging for `--software-render` |
| `GhostSpawn/WpfRendering.cs` | WPF software rendering for `--screenshot` and `--software-render` (per-user switch, journal, crash repair) |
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
