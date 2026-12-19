# Test fixture: a hardware-rendered WPF window filled with one solid colour, so parallel --screenshot runs can each
# check that their PNG shows only their own window. -Left/-Top place it differently per run.
param([string]$Color = '#2266CC', [string]$Title = 'GhostSpawn colour', [int]$Left = 0, [int]$Top = 0, [int]$Seconds = 60)
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$w = New-Object Windows.Window
$w.Title = $Title
$w.WindowStartupLocation = 'Manual'; $w.Left = $Left; $w.Top = $Top; $w.Width = 640; $w.Height = 480
$w.Background = [Windows.Media.SolidColorBrush][Windows.Media.ColorConverter]::ConvertFromString($Color)
$t = New-Object Windows.Threading.DispatcherTimer; $t.Interval = [TimeSpan]::FromSeconds($Seconds)
$t.Add_Tick({ $w.Close() }); $t.Start()
[void]$w.ShowDialog()
