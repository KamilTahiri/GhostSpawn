# Command-line and child environment tests. Exit code = number of failed checks.
param([string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe")
$Exe = (Resolve-Path $Exe).Path
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }
function Invoke-Cli([string]$arguments, [hashtable]$variables) {
    $psi = New-Object Diagnostics.ProcessStartInfo $Exe, $arguments
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    if ($null -ne $variables) {
        foreach ($name in $renderNames) { $psi.EnvironmentVariables.Remove($name) }
        foreach ($name in $variables.Keys) { $psi.EnvironmentVariables[$name] = $variables[$name] }
        $psi.EnvironmentVariables['GS_TEST_INHERITED'] = 'a=b ' + [char]0x03A9
    }
    $p = [Diagnostics.Process]::Start($psi)
    $err = $p.StandardError.ReadToEndAsync(); $out = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
    [pscustomobject]@{ Out = $out; Err = $err.Result; Code = $p.ExitCode }
}

# The version comes from the project file, the commit from the exe's own file properties.
$version = ([xml](Get-Content "$PSScriptRoot\..\GhostSpawn\GhostSpawn.csproj" -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$commit = if ((Get-Item $Exe).VersionInfo.ProductVersion -match '\+([0-9a-f]{7})') { "+$($Matches[1])" } else { '' }
$expected = "ghostspawn $version$commit"
foreach ($flag in '--version', '-V', '-v --version') {
    $r = Invoke-Cli $flag
    Check ($r.Code -eq 0) "${flag}: exits 0 (got $($r.Code))"
    Check ($r.Out -ceq "$expected`r`n") "${flag}: prints exactly '$expected' (got '$($r.Out.Trim())')"
    Check ($r.Err -eq '') "${flag}: writes nothing to stderr"
}
$r = Invoke-Cli '--help'
Check ($r.Out -cmatch '-r, --software-render') '--help lists -r, --software-render'
Check ($r.Code -eq 0 -and $r.Out -cmatch '-V, --version' -and $r.Out -cmatch '-v, --verbose') '--help: exits 0 and lists -V, --version and -v, --verbose'
$r = Invoke-Cli '-v'
Check ($r.Code -eq 125 -and $r.Out -eq '') "-v alone is still --verbose: no command, exits 125 (got $($r.Code))"
$r = Invoke-Cli '--no-such-option'
Check ($r.Code -eq 125 -and $r.Err -match "unknown option '--no-such-option'") "an unknown option exits 125 (got $($r.Code))"
foreach ($options in '--keep-gpu --software-render', '-r -g') {
    $r = Invoke-Cli "$options -- cmd /c exit 0"
    Check ($r.Code -eq 125 -and $r.Err -match '--software-render.*--keep-gpu') "conflicting options rejected: $options"
}

# Read only the relevant values from inside the wrapped process. Seed its parent through ProcessStartInfo.
$renderNames = 'WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS','QTWEBENGINE_CHROMIUM_FLAGS','QT_OPENGL',
    'QT_QUICK_BACKEND','QSG_RHI_BACKEND','QSG_RHI_PREFER_SOFTWARE_RENDERER','J2D_D3D'
$parent = @{}
foreach ($name in $renderNames) { $parent[$name] = [Environment]::GetEnvironmentVariable($name) }
$wpfKey = 'HKEY_CURRENT_USER\Software\Microsoft\Avalon.Graphics'
$before = [Microsoft.Win32.Registry]::GetValue($wpfKey, 'DisableHWAcceleration', $null)
$probe = {
    @{
        web = $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS
        engine = $env:QTWEBENGINE_CHROMIUM_FLAGS
        gl = $env:QT_OPENGL
        quick = $env:QT_QUICK_BACKEND
        api = $env:QSG_RHI_BACKEND
        prefer = $env:QSG_RHI_PREFER_SOFTWARE_RENDERER
        java = $env:J2D_D3D
        inherited = $env:GS_TEST_INHERITED -ceq ('a=b ' + [char]0x03A9)
        wpf = [Microsoft.Win32.Registry]::GetValue('HKEY_CURRENT_USER\Software\Microsoft\Avalon.Graphics', 'DisableHWAcceleration', $null)
    } | ConvertTo-Json -Compress
}
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($probe.ToString()))
function Get-RenderProbe([string]$options, [hashtable]$variables = @{}) {
    $result = Invoke-Cli "--no-tray -t 15 $options -- powershell.exe -NoProfile -NonInteractive -EncodedCommand $encoded" $variables
    if ($result.Code -ne 0 -or -not $result.Out) { throw "Probe failed ($options): $($result.Err)" }
    $result.Out | ConvertFrom-Json
}

$shot = Join-Path ([IO.Path]::GetTempPath()) "ghostspawn-cli-$([guid]::NewGuid().ToString('N')).png"
try {
    foreach ($options in '', "-s ""$shot""", "-g -s ""$shot""") {
        $r = Get-RenderProbe $options
        Check ($null -eq $r.web -and $null -eq $r.engine -and $null -eq $r.gl -and $null -eq $r.quick -and
            $null -eq $r.api -and $null -eq $r.prefer -and $null -eq $r.java) "no framework injection without opt-in ($options)"
        $expectedWpf = if ($options.StartsWith('-s')) { 1 } else { $before }
        Check ($r.wpf -eq $expectedWpf) "original WPF behaviour ($options)"
    }
}
finally { Remove-Item -LiteralPath $shot -Force -ErrorAction SilentlyContinue }

$r = Get-RenderProbe '--software-render'
Check ($r.wpf -eq 1) 'software rendering enables WPF even without a screenshot'
Check ($r.web -ceq '--disable-gpu --disable-gpu-compositing' -and $r.engine -ceq '--disable-gpu') 'browser switches injected'
Check ($r.gl -ceq 'software' -and $r.quick -ceq 'software' -and $r.prefer -ceq '1' -and $null -eq $r.api) 'Qt defaults use a valid software adapter preference'
Check ($r.java -ceq 'false') 'Java2D Direct3D pipeline disabled'
Check $r.inherited 'unrelated Unicode variable containing an equals sign survives'

$custom = @{
    WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--lang=fr "--disable-gpu" --other="two words"'
    QTWEBENGINE_CHROMIUM_FLAGS = '--disable-gpu-compositing --label="a --disable-gpu b"'
    qt_opengl = 'desktop'
    QT_QUICK_BACKEND = 'rhi'
    QSG_RHI_BACKEND = 'd3d11'
    QSG_RHI_PREFER_SOFTWARE_RENDERER = '0'
    J2D_D3D = 'true'
}
$r = Get-RenderProbe '-r' $custom
Check ($r.web -ceq ($custom.WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS + ' --disable-gpu-compositing')) 'WebView2 preserves quoting, appends only the missing switch'
Check ($r.engine -ceq ($custom.QTWEBENGINE_CHROMIUM_FLAGS + ' --disable-gpu')) 'Qt WebEngine ignores substrings and quoted values when matching switches'
Check ($r.gl -ceq 'desktop' -and $r.quick -ceq 'rhi' -and $r.api -ceq 'd3d11' -and $r.prefer -ceq '0') 'caller Qt choices preserved case-insensitively'
Check ($r.java -ceq 'true') 'caller Java2D choice preserved'
$custom.WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--disable-gpu-compositing --disable-gpu'
$custom.QTWEBENGINE_CHROMIUM_FLAGS = '--lang=de --disable-gpu'
$r = Get-RenderProbe '--software-render' $custom
Check ($r.web -ceq $custom.WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS -and $r.engine -ceq $custom.QTWEBENGINE_CHROMIUM_FLAGS) 'complete flags are unchanged'
$r = Get-RenderProbe '' $custom
Check ($r.web -ceq $custom.WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS -and $r.engine -ceq $custom.QTWEBENGINE_CHROMIUM_FLAGS -and
    $r.gl -ceq 'desktop' -and $r.quick -ceq 'rhi' -and $r.java -ceq 'true') 'no opt-in preserves inherited settings verbatim'
$r = Get-RenderProbe '-r' @{ WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--lang=fr -- page' }
Check ($r.web -ceq '--disable-gpu --disable-gpu-compositing --lang=fr -- page') 'switches stay ahead of the argument terminator'
Check ([Microsoft.Win32.Registry]::GetValue($wpfKey, 'DisableHWAcceleration', $null) -eq $before) 'original WPF setting restored'
Check (@($renderNames | Where-Object { [Environment]::GetEnvironmentVariable($_) -cne $parent[$_] }).Count -eq 0) 'parent environment unchanged'
exit $failed
