# Using GhostSpawn

The full command-line reference, warnings, the tray icon and examples. For what GhostSpawn cannot do, see
[LIMITATIONS.md](LIMITATIONS.md); for agent setup, [AI-AGENTS.md](AI-AGENTS.md).

## Command line

```
ghostspawn [options] -- <command> [args...]
```

| Option | Description |
|---|---|
| `-t`, `--timeout <sec>` | Kill the whole process tree after `<sec>` seconds (exit code `124`). Always set one for apps that do not exit on their own. |
| `-w`, `--wait-all` | Wait until every process in the tree has exited, not just the main one. Needed for launcher stubs (Windows 11 `notepad.exe`) and `cmd /c start app.exe`. |
| `-s`, `--screenshot <png>` | Just before the processes are killed, save the hidden desktop as a PNG: every visible window, composited in Z-order. |
| `-g`, `--keep-gpu` | Leave WPF's rendering setting alone when taking a screenshot. |
| `-r`, `--software-render` | Request [software rendering](#software-rendering) for WPF, WebView2/Tauri, Qt and Java2D, with or without a screenshot. |
| `-a`, `--allow-audio` | Do not mute the command's audio (muted by default); the tray icon can still mute it live. |
| `--no-tray` | Do not show the [tray icon](#tray-icon) for this run (`GHOSTSPAWN_NO_TRAY=1` does the same for every run). |
| `-v`, `--verbose` | Log the Win32 calls, desktop name, PIDs, windows on the hidden desktop, audio and cleanup steps to stderr. |
| `-d`, `--desktop <name>` | Desktop name (default `GhostSpawn_<pid>_<guid>`, unique per run); an existing desktop with that name is reused, so parallel runs must not pass the same name. |
| `-h`, `--help` | Show help. |
| `-V`, `--version` | Print the version and the commit it was built from, e.g. `ghostspawn 0.5.0+1a2b3c4`, and exit with `0`. (Lowercase `-v` is `--verbose`.) |

If you leave out `--`, the first argument that is not an option starts the command.

### Exit codes

| Code | Meaning |
|---|---|
| *n* | The command's own exit code |
| `124` | `--timeout` reached |
| `130` | Ctrl+C, Ctrl+Break, the console window was closed, or *Stop* in the [tray icon](#tray-icon) |
| `125` | ghostspawn itself failed (bad arguments, a Win32 error) |

## Software rendering

If a window captures white or only part of its content appears, try the same command with `-r`.

```powershell
ghostspawn -t 10 --software-render -s app.png -- .\MyApp.exe
```

`--screenshot` alone still switches only WPF to software rendering. Use `--keep-gpu` to skip that switch.
`--software-render` also works without `--screenshot`, for example when a test takes its own screenshots.
Combining `--software-render` and `--keep-gpu` is a usage error (exit `125`).

Only the command and children that inherit its environment receive the following settings. GhostSpawn leaves
the calling shell and the user and system environments unchanged.

| Framework | Environment variable | Change |
|---|---|---|
| WebView2, including Tauri on Windows | `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS` | Append missing `--disable-gpu` and `--disable-gpu-compositing` switches |
| Qt WebEngine | `QTWEBENGINE_CHROMIUM_FLAGS` | Append `--disable-gpu` if missing |
| Qt OpenGL | `QT_OPENGL` | Default to `software` |
| Qt Quick / QML | `QT_QUICK_BACKEND` | Default to `software` |
| Qt Quick with a hardware interface (RHI) | `QSG_RHI_PREFER_SOFTWARE_RENDERER` | Default to `1` |
| Java2D (AWT/Swing) | `J2D_D3D` | Default to `false` |

Existing single-value settings take precedence. Browser arguments keep their original quoting and order.
**WPF is the exception to child-only scope.** Its [temporary per-user switch](LIMITATIONS.md#wpf-apps-and-gpu-rendering)
can affect other WPF apps started during the run. See [rendering limits](LIMITATIONS.md#software-rendering-coverage)
for GPU-dependent content, native games and standalone browsers.

## Warnings

When the app is already running outside ghostspawn in your login session (same exe path, not in this
run's job, not in another ghostspawn run), ghostspawn writes one line to stderr before the command starts, then carries on:

```
ghostspawn: warning: already-running exe="C:\...\Code.exe" pids=1234,5678 hint="..."
```

If that happened, the main process then exits with `0` within 10 s, and no window of the command ever appeared on
the hidden desktop, the command most likely handed its work to that other copy (see
[Known limitations](LIMITATIONS.md#known-limitations)). ghostspawn adds a second line at the end of the run:

```
ghostspawn: warning: likely-handoff exe="C:\...\Code.exe" exit=0 elapsed=6.1s hint="..."
```

Shells and runtimes (`powershell`, `pwsh`, `cmd`, `conhost`, `node`, `dotnet`, `python`, `pythonw`, `java`, `wt`) and ghostspawn itself
never trigger it, because copies of them always run; a `.cmd`/`.bat` command runs as `cmd.exe`. The warning says
nothing about which app is risky: it only reports the other copy. `GHOSTSPAWN_NO_INSTANCE_WARNING=1` turns both lines off.

## Tray icon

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

How the runs it lists are published is in [ARCHITECTURE.md](ARCHITECTURE.md#parallel-runs).

## Examples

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

### Browsers

Browsers need a fresh, temporary profile. Your open browser holds a lock on its profile, and Chromium looks for
the running instance only on its own desktop, so it does not find yours. It exits without showing anything (Edge 159,
measured: exit code `21`, "Failed to create a ProcessSingleton"):

```powershell
ghostspawn -t 15 -w -s page.png -- msedge --user-data-dir=$env:TEMP\gs-edge --no-first-run --no-default-browser-check https://example.com
```

Add `--inprivate` (Edge) when you check page colours. Even a fresh Edge profile signs in with the Windows account and
shows a "sync" dialog that dims the page. Chrome works the same way, without `--inprivate`. Delete the profile folder afterwards.
