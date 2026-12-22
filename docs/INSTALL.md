# Installing GhostSpawn

Requirements: Windows 10 version 1703 or later (developed and tested on Windows 11). The release binaries are
self-contained, so no .NET runtime is needed.

## Option 1: one-command install (recommended)

```powershell
irm https://raw.githubusercontent.com/KamilTahiri/GhostSpawn/main/install.ps1 | iex
```

[`install.ps1`](../install.ps1) downloads the latest release for your machine (x64 or ARM64), refuses it unless its
SHA-256 matches the release's `SHA256SUMS.txt`, puts `ghostspawn.exe` in `%LOCALAPPDATA%\Programs\GhostSpawn` and adds
that folder to your user `PATH` if it is not there yet. Run it again to update. Read it first if you like: it is short.
Saved as a file it takes `-Version v0.4.2`, `-InstallDir <dir>`, `-Arch x64|arm64` and `-NoPath`.

> **The binary is not code-signed.** Windows Defender SmartScreen may show "Windows protected your PC" the first
> time you run it (choose *More info → Run anyway*). Files downloaded in a browser can also be unblocked with
> `Unblock-File .\ghostspawn.exe`. If you'd rather not trust a prebuilt binary, compare it with `SHA256SUMS.txt`
> or build it yourself ([option 3](#option-3-build-from-source)).

## Option 2: download a release by hand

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

## Option 3: build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/KamilTahiri/GhostSpawn.git
cd GhostSpawn\GhostSpawn
dotnet publish -c Release -o ..\publish                      # x64:   ..\publish\ghostspawn.exe (~11 MB)
dotnet publish -c Release -r win-arm64 -o ..\publish-arm64   # ARM64: native build for Windows on ARM
```

The x64 build also runs on ARM64 Windows 11 under emulation; the `win-arm64` build is native. Copy
`publish\ghostspawn.exe` to a folder on your `PATH` (for example the `$dir` above).

To run the test scripts against your build, see [TESTING.md](TESTING.md).
