# Command-line tests that start nothing: version, help and usage errors. Exit code = number of failed checks.
param([string]$Exe = "$PSScriptRoot\..\GhostSpawn\bin\Release\net10.0\win-x64\ghostspawn.exe")
$Exe = (Resolve-Path $Exe).Path
$failed = 0
function Check($ok, $text) { if ($ok) { "PASS $text" } else { "FAIL $text"; $script:failed++ } }
function Invoke-Cli([string]$arguments) {
    $psi = New-Object Diagnostics.ProcessStartInfo $Exe, $arguments
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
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
Check ($r.Code -eq 0 -and $r.Out -cmatch '-V, --version' -and $r.Out -cmatch '-v, --verbose') '--help: exits 0 and lists -V, --version and -v, --verbose'
$r = Invoke-Cli '-v'
Check ($r.Code -eq 125 -and $r.Out -eq '') "-v alone is still --verbose: no command, exits 125 (got $($r.Code))"
$r = Invoke-Cli '--no-such-option'
Check ($r.Code -eq 125 -and $r.Err -match "unknown option '--no-such-option'") "an unknown option exits 125 (got $($r.Code))"
exit $failed
