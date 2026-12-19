# Test fixture: a wide WPF window (hardware-rendered, like most modern desktop apps) with 5 coloured columns,
# a #00FF00 marker strip at the far left and a #FF00FF marker strip at the far right of the client area.
# The window is as wide as the screen allows; a screenshot must contain both markers and all 5 columns.
param([int]$Seconds = 30)
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$cols = '#FF0000', '#0000FF', '#FFFF00', '#00FFFF', '#FF8000'
$grid = New-Object Windows.Controls.Grid
$grid.ColumnDefinitions.Add((New-Object Windows.Controls.ColumnDefinition -Property @{ Width = [Windows.GridLength]::new(24) }))
foreach ($c in $cols) { $grid.ColumnDefinitions.Add((New-Object Windows.Controls.ColumnDefinition)) }
$grid.ColumnDefinitions.Add((New-Object Windows.Controls.ColumnDefinition -Property @{ Width = [Windows.GridLength]::new(24) }))
$brush = { param($hex) [Windows.Media.SolidColorBrush][Windows.Media.ColorConverter]::ConvertFromString($hex) }
$all = @('#00FF00') + $cols + @('#FF00FF')
for ($i = 0; $i -lt $all.Count; $i++) {
    $b = New-Object Windows.Controls.Border; $b.Background = & $brush $all[$i]
    [Windows.Controls.Grid]::SetColumn($b, $i); [void]$grid.Children.Add($b)
}
$w = New-Object Windows.Window
$w.Title = 'GhostSpawn wide WPF'
$w.WindowStartupLocation = 'Manual'; $w.Left = 0; $w.Top = 0
$w.Width = [Windows.SystemParameters]::WorkArea.Width; $w.Height = 600
$w.Content = $grid
$t = New-Object Windows.Threading.DispatcherTimer; $t.Interval = [TimeSpan]::FromSeconds($Seconds)
$t.Add_Tick({ $w.Close() }); $t.Start()
[void]$w.ShowDialog()
