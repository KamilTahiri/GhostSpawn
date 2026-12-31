# Capture the same offline WebView2 canvas with and without --software-render.
param(
    [string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe",
    [switch]$KeepImages
)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
$project = "$PSScriptRoot\fixtures\WebView2Probe"
& dotnet build $project -c Release -warnaserror
if ($LASTEXITCODE) { exit 1 }
$probe = "$project\bin\Release\net10.0-windows\WebView2Probe.exe"
$work = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-webview2-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }

try {
    foreach ($mode in 'default', 'software') {
        $flag = if ($mode -eq 'software') { '--software-render' } else { '' }
        $png = "$work\$mode.png"
        $ready = "$work\$mode.pid"
        $profile = "$work\$mode-profile"
        $psi = New-Object Diagnostics.ProcessStartInfo
        $psi.FileName = $Exe
        $psi.Arguments = "--no-tray -v -t 12 -s ""$png"" $flag -- ""$probe"" ""$profile"" ""$ready"""
        $psi.UseShellExecute = $false
        $psi.RedirectStandardError = $true
        $psi.EnvironmentVariables.Remove('WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS')
        $psi.EnvironmentVariables.Remove('WEBVIEW2_USER_DATA_FOLDER')
        $p = [Diagnostics.Process]::Start($psi)
        $log = $p.StandardError.ReadToEndAsync()
        $browser = $null
        while (-not $p.WaitForExit(100)) {
            if (Test-Path -LiteralPath $ready) {
                $browserId = Get-Content -LiteralPath $ready -ErrorAction SilentlyContinue
                if ($browserId -match '^\d+$') {
                    $browser = Get-CimInstance Win32_Process -Filter "ProcessId=$browserId"
                    break
                }
            }
        }
        $p.WaitForExit()
        $ok = $p.ExitCode -eq 124 -and $browser -and (Test-Path -LiteralPath $png)
        $p.Dispose()
        Check $ok "$mode WebView2: page painted on the hidden desktop and PNG written"
        if (-not $ok) { $log.Result; continue }
        $flags = @('--disable-gpu', '--disable-gpu-compositing' | Where-Object {
            $browser.CommandLine -match "(?:^|\s)$_(?:\s|$)"
        })
        "  $mode browser GPU switches: $($flags -join ' ')"
        if ($flag) { Check ($flags.Count -eq 2) 'software WebView2: both switches reached the runtime' }

        # The default may already work on this GPU. Record both results, require all colours with the flag.
        $pixels = & "$PSScriptRoot\check-colors.ps1" -Path $png -Colors '16856B','F6AC37','6149CF' -MinPixels 20000
        $complete = $LASTEXITCODE -eq 0
        $pixels | ForEach-Object { "  $mode $($_ -replace '^(PASS|FAIL) ', '')" }
        if ($flag) { Check $complete 'software WebView2: all three canvas colours cover at least 20,000 pixels each' }
    }
}
finally {
    # WebView2 can keep the temporary cookie database open briefly after the host exits.
    foreach ($mode in 'default', 'software') {
        $profile = "$work\$mode-profile"
        for ($i = 0; $i -lt 40 -and (Test-Path -LiteralPath $profile); $i++) {
            Remove-Item -LiteralPath $profile -Recurse -Force -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $profile) { Start-Sleep -Milliseconds 250 }
        }
        if (Test-Path -LiteralPath $profile) { throw "WebView2 profile still in use: $profile" }
    }
    if ($KeepImages) { "images kept in $work" }
    else { Remove-Item -LiteralPath $work -Recurse -Force }
}
exit $failed
