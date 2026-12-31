# Limitations

The limits of running on a hidden desktop and when software rendering can help. Most of these follow from
the design in [ARCHITECTURE.md](ARCHITECTURE.md).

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
  ghostspawn prints an `already-running` [warning](USAGE.md#warnings) when another copy runs, and `likely-handoff` when the
  command then exits with `0` without showing a window.
  See [What GhostSpawn does not do](#what-ghostspawn-does-not-do).
- **Launcher stubs** exit right after starting the real app (Windows 11 `notepad.exe`, `cmd /c start ...`). Without
  `--wait-all`, ghostspawn treats that as the end of the command and kills the app.
- **MessageBox and system sounds are not muted.** Windows plays `MessageBox`, `MessageBeep` and event sounds through
  the shared *System Sounds* session, which belongs to no single process. Muting it would silence the whole system,
  so ghostspawn leaves it alone. Audio played for the app by a process outside the job is not muted either.
- **Your own copy can start muted for a moment.** Only when ghostspawn is force-killed right after the app opened its
  audio, before its watchdog is ready (about a second). A copy of the same app you open in that gap starts muted and is
  unmuted as soon as the watchdog is up, normally within 1 to 3 seconds. Without a watchdog
  (`GHOSTSPAWN_NO_WATCHDOG=1`, or ghostspawn inside a packaged app's container with no usable Explorer) it can stay muted:
  start it through ghostspawn once and let that run end, or unmute it in the Volume mixer.
- **An app can be silent for its own reasons.** Roblox Studio, for one, mutes its engine while its window is in the
  background, and its log of one session (December 2026) shows it staying muted after it came to the front, until its
  window lost and regained focus. If the Volume mixer does not show the app as muted, click another window and then the
  app.
- **GPU-rendered windows** may capture blank or stale even while the app keeps working. See
  [software rendering coverage](#software-rendering-coverage).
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
- **Some buttons need a person.** An app can ignore generated clicks. Roblox Studio's MCP permissions window took
  every automated click except those on *Save*, on the visible desktop too (December 2026). Ask the user to do such
  a step instead of retrying it.
- **Parallel runs** of independent apps are fully isolated (own desktop, job, screenshot, audio state). Two limits
  remain: single-instance apps (Chrome or Edge without a separate `--user-data-dir`) still hand off to an instance
  that is already running, and the [WPF switch](#wpf-apps-and-gpu-rendering) is shared by the user.

## Software rendering coverage

[`--software-render`](USAGE.md#software-rendering) requests CPU rendering at startup. It can cost more CPU and
leave out effects that need the GPU. An app can override the request.

| UI or renderer | What to expect |
|---|---|
| WPF | Uses the same temporary per-user setting as `--screenshot`. |
| WebView2 / Tauri and Qt WebEngine | Passes GPU switches to the embedded Chromium engine. WebGL can become unavailable even when ordinary page content renders correctly. Elevated WebView2 hosts can ignore environment overrides. |
| Qt Quick / QML | Requests the software scene graph. Shader effects and custom GPU drawing may be missing. If the app uses RHI, it can prefer a software adapter such as WARP. |
| Qt OpenGL | Requires a Qt build with dynamic OpenGL selection and a software library such as `opengl32sw.dll` shipped with the app. |
| Java2D / Swing | Disables the Windows Direct3D pipeline unless the JVM explicitly selects it. JavaFX uses a separate renderer. |
| Standalone Chromium, Electron and other custom hosts | No generic environment switch. Pass the app's own options after `--` if it supports them, for example `--disable-gpu`. |

**Native Direct3D 11/12, OpenGL and Vulkan apps** control their own presentation. A game engine that stops
drawing when Windows reports its window as occluded has no new frames to capture. Changing the renderer
cannot make the desktop visible. If the app has no offscreen mode, it may need an active virtual display or
a separate Windows session with an active desktop. See [Direct3D and OpenGL apps](#direct3d-and-opengl-apps).

## WPF apps and GPU rendering

Hardware-rendered WPF (Direct3D 9) never delivers its frames to a window on a desktop that is not shown.
`PrintWindow`, `BitBlt` and even the app's own window DC return a blank client area, or a stale, partial frame
painted before the first Direct3D present. Software-rendered WPF captures exactly.

WPF has no per-process switch that an outside tool can set. It only has the per-user value
`HKCU\Software\Microsoft\Avalon.Graphics\DisableHWAcceleration`. For `--software-render` or `--screenshot` without
`--keep-gpu`, GhostSpawn sets it to `1` before the command starts and restores the original afterwards.

- The original value and the PIDs of the ghostspawn runs that need it are kept in `%USERPROFILE%\.ghostspawn\wpf-render.json`.
- Overlapping runs share it; the last one restores it.
- After a hard kill, the run's watchdog restores it (or else the next ghostspawn run).
- A value you already set to `1` is left alone.

A WPF app you start yourself while the switch is active also renders in software. `--keep-gpu` skips the
switch for a screenshot run. It cannot undo another run's setting or be combined with `--software-render`.

## Direct3D and OpenGL apps

Capture depends on how the app hands frames to Windows. These results come from a hidden desktop on Windows 11
build 26200 with Direct3D 11 on Intel and NVIDIA hardware and OpenGL on Intel hardware.

| The app presents with | Capture |
|---|---|
| Direct3D 11, flip model (`DXGI_SWAP_EFFECT_FLIP_*`) | Correct, and later frames show up too |
| Direct3D 11, blt model (`DXGI_SWAP_EFFECT_DISCARD`, `SEQUENTIAL`) | Blank: only the window background |
| OpenGL (`SwapBuffers`) | Blank: only the window background |

In both Direct3D models, `Present` returned `DXGI_STATUS_OCCLUDED`. In the blt model the correct frame stayed in
the back buffer. Direct3D's software renderer (WARP) gave the same result. Upgrading to flip presentation only
helped while the app kept drawing. GhostSpawn leaves Windows presentation settings alone.

A window can respond to input and show its menus while an embedded 3D view stays white. `--verbose` reports a
hint when the entire window captures as a single colour. It cannot detect a blank region inside a window.
