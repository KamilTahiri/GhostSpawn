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
  colours. Every window is drawn in Z-order, dialogs on top. For blank windows, try [`--software-render`](docs/USAGE.md#software-rendering).
- **Silent by default.** Audio from the command is muted, and the original mute state of each app is restored afterwards.
- **A tray icon while it runs.** A small ghost in the notification area lists the active runs with a live timer, and
  mutes, unmutes or stops any of them cleanly. It exists only while something runs.

It is a single self-contained `.exe` (no .NET runtime needed) built from plain Win32 calls, with no NuGet dependencies.

## Install

Requires Windows 10 version 1703 or later (developed and tested on Windows 11).

```powershell
irm https://raw.githubusercontent.com/KamilTahiri/GhostSpawn/main/install.ps1 | iex
```

> The binary is not code-signed, so SmartScreen may warn on first run: see [the SmartScreen and SHA-256 note](docs/INSTALL.md#option-1-one-command-install-recommended).

[`install.ps1`](install.ps1) downloads the latest release for your machine (x64 or ARM64), checks its SHA-256, and
puts `ghostspawn.exe` on your user `PATH`. Run it again to update. Manual download, installer options and building from source: [docs/INSTALL.md](docs/INSTALL.md).

## Quick start

```
ghostspawn [options] -- <command> [args...]
```

```powershell
# Run a test suite that opens windows, without them ever showing up
ghostspawn -t 300 -- dotnet test

# Start a GUI app for 10 seconds and capture what it shows
ghostspawn -t 10 -w -s app.png -- .\bin\Debug\MyApp.exe
```

Always pass `-t` for apps that do not exit on their own, and `-w` for launcher stubs. Exit codes: the command's own,
`124` on timeout, `130` on Ctrl+C or *Stop*, `125` if ghostspawn itself failed. Browsers need a fresh
`--user-data-dir`. Every option, the warnings and the tray icon: [docs/USAGE.md](docs/USAGE.md).

## Documentation

- [docs/INSTALL.md](docs/INSTALL.md): one-command install, manual download, building from source.
- [docs/USAGE.md](docs/USAGE.md): all options and exit codes, instance warnings, the tray icon, examples, browsers.
- [docs/AI-AGENTS.md](docs/AI-AGENTS.md): a ready-to-paste rule for `CLAUDE.md` / `AGENTS.md`, and enforcing it with hooks.
- [docs/LIMITATIONS.md](docs/LIMITATIONS.md): what GhostSpawn does not do, known limitations, WPF and GPU rendering.
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md): how it works (desktop, job, screenshots, audio, watchdog), source layout.
- [docs/TESTING.md](docs/TESTING.md): the test scripts in `tests\` and what each one checks.

## License

GhostSpawn is licensed under the [Apache License, Version 2.0](LICENSE).
