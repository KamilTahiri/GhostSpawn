# Installs GhostSpawn for the current user (no admin rights needed).
#
#   irm https://raw.githubusercontent.com/KamilTahiri/GhostSpawn/main/install.ps1 | iex
#
# It downloads the release zip for this machine (x64 or ARM64) from GitHub Releases, checks it against the
# release's SHA256SUMS.txt, puts ghostspawn.exe in %LOCALAPPDATA%\Programs\GhostSpawn and adds that folder to
# the user PATH if it is not there yet. Run it again to update.
#
# Run as a file to pass options:
#   powershell -ExecutionPolicy Bypass -File install.ps1 [-Version v0.4.2] [-InstallDir <dir>] [-Arch x64|arm64] [-NoPath]
# With `irm | iex`, the same options come from GHOSTSPAWN_VERSION, GHOSTSPAWN_INSTALL_DIR, GHOSTSPAWN_ARCH and
# GHOSTSPAWN_NO_PATH=1. GITHUB_TOKEN (or GH_TOKEN) is sent to the GitHub API if set.
param(
    [string]$Version = $env:GHOSTSPAWN_VERSION,
    [string]$InstallDir = $env:GHOSTSPAWN_INSTALL_DIR,
    [string]$Arch = $env:GHOSTSPAWN_ARCH,
    [switch]$NoPath = ($env:GHOSTSPAWN_NO_PATH -eq '1')
)

function Install-GhostSpawn {
    param([string]$Version, [string]$InstallDir, [string]$Arch, [bool]$NoPath)

    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'   # the progress bar makes downloads in Windows PowerShell 5.1 very slow
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $repo = 'KamilTahiri/GhostSpawn'
    if (-not $InstallDir) { $InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\GhostSpawn' }
    if (-not $Arch) { $Arch = Get-MachineArch }
    if ($Arch -notin 'x64', 'arm64') { throw "Unsupported architecture '$Arch' (GhostSpawn ships x64 and arm64)." }

    $headers = @{ 'User-Agent' = 'ghostspawn-installer'; 'Accept' = 'application/vnd.github+json' }
    $token = if ($env:GITHUB_TOKEN) { $env:GITHUB_TOKEN } else { $env:GH_TOKEN }
    if ($token) { $headers['Authorization'] = "Bearer $token" }

    # 1. Find the release and its two assets.
    $tag = if ($Version) { if ($Version.StartsWith('v')) { $Version } else { "v$Version" } }
    $api = if ($tag) { "https://api.github.com/repos/$repo/releases/tags/$tag" } else { "https://api.github.com/repos/$repo/releases/latest" }
    Write-Host "GhostSpawn installer: looking up $(if ($tag) { $tag } else { 'the latest release' }) for win-$Arch"
    try { $release = Invoke-RestMethod -Uri $api -Headers $headers }
    catch {
        $status = try { [int]$_.Exception.Response.StatusCode } catch { 0 }
        if ($status -eq 404) {
            throw "No release $(if ($tag) { $tag } else { '(latest)' }) found at github.com/$repo/releases. Check the version, or set GITHUB_TOKEN if the repository is private."
        }
        throw "Could not reach the GitHub API ($api): $($_.Exception.Message)"
    }
    $zipName = "ghostspawn-$($release.tag_name)-win-$Arch.zip"
    $zipAsset = $release.assets | Where-Object name -eq $zipName
    $sumAsset = $release.assets | Where-Object name -eq 'SHA256SUMS.txt'
    if (-not $zipAsset) { throw "Release $($release.tag_name) has no $zipName." }
    if (-not $sumAsset) { throw "Release $($release.tag_name) has no SHA256SUMS.txt; refusing to install an unverified download." }

    $work = Join-Path ([IO.Path]::GetTempPath()) ("ghostspawn-install-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory $work | Out-Null
    try {
        # 2. Download through the API asset URL (works for public and private releases) and verify the hash.
        $dl = $headers.Clone(); $dl['Accept'] = 'application/octet-stream'
        $zip = Join-Path $work $zipName
        $sums = Join-Path $work 'SHA256SUMS.txt'
        Invoke-WebRequest -Uri $zipAsset.url -Headers $dl -OutFile $zip -UseBasicParsing
        Invoke-WebRequest -Uri $sumAsset.url -Headers $dl -OutFile $sums -UseBasicParsing

        $expected = Get-Content $sums | ForEach-Object {
            $parts = $_.Trim() -split '\s+', 2
            if ($parts.Count -eq 2 -and $parts[1].TrimStart('*') -eq $zipName) { $parts[0].ToLowerInvariant() }
        } | Select-Object -First 1
        if (-not $expected) { throw "SHA256SUMS.txt has no entry for $zipName." }
        $actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { throw "SHA-256 mismatch for ${zipName}: expected $expected, got $actual. Nothing was installed." }
        Write-Host "  verified $zipName (SHA-256 $actual)"

        # 3. Extract and copy ghostspawn.exe into place.
        $unpacked = Join-Path $work 'unpacked'
        Expand-Archive $zip $unpacked
        $exe = Join-Path $unpacked 'ghostspawn.exe'
        if (-not (Test-Path $exe)) { throw "$zipName does not contain ghostspawn.exe." }
        New-Item -ItemType Directory -Force $InstallDir | Out-Null
        $target = Join-Path $InstallDir 'ghostspawn.exe'
        try { Copy-Item $exe $target -Force }
        catch { throw "Could not replace $target (is a ghostspawn run or its tray icon still active?): $($_.Exception.Message)" }
        $license = Join-Path $unpacked 'LICENSE'
        if (Test-Path $license) { Copy-Item $license (Join-Path $InstallDir 'LICENSE') -Force }
        Unblock-File $target -ErrorAction SilentlyContinue
        Write-Host "  installed $target"
    }
    finally {
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 4. Add the folder to the user PATH once.
    if ($NoPath) { Write-Host "  PATH left unchanged (-NoPath)" }
    else {
        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        $entries = @($userPath -split ';' | Where-Object { $_ })
        if ($entries | Where-Object { $_.TrimEnd('\') -ieq $InstallDir.TrimEnd('\') }) {
            Write-Host "  $InstallDir is already on the user PATH"
        }
        else {
            [Environment]::SetEnvironmentVariable('Path', (($entries + $InstallDir) -join ';'), 'User')
            Write-Host "  added $InstallDir to the user PATH"
        }
        if (($env:Path -split ';') -notcontains $InstallDir) { $env:Path = "$env:Path;$InstallDir" }
    }

    Write-Host "GhostSpawn $($release.tag_name) is installed. Open a new terminal and run: ghostspawn --help"
}

function Get-MachineArch {
    # The OS architecture, not this process's: x64 PowerShell on Windows on ARM still gets the native ARM64 build.
    try {
        $os = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        if ($os) { return $os.ToLowerInvariant() }
    } catch { }
    $raw = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    switch ($raw) { 'AMD64' { 'x64' } 'ARM64' { 'arm64' } default { $raw } }
}

if ($env:GHOSTSPAWN_INSTALLER_NO_RUN -ne '1') {   # tests load the functions without installing
    Install-GhostSpawn -Version $Version -InstallDir $InstallDir -Arch $Arch -NoPath $NoPath.IsPresent
}
