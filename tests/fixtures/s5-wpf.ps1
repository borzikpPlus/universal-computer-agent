# Spike S5 fixture: a WPF window (UI Automation's own provider, not the Win32 proxies) whose text changes every -TickMs
# by itself. It closes itself after -Seconds.
param([string]$Title = "UCA S5 wpf", [int]$X = 140, [int]$Y = 140, [int]$Seconds = 600, [int]$TickMs = 2000)
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$w = New-Object System.Windows.Window
$w.Title = $Title; $w.Left = $X; $w.Top = $Y; $w.Width = 420; $w.Height = 220
$panel = New-Object System.Windows.Controls.StackPanel
$text = New-Object System.Windows.Controls.TextBlock
$text.Text = 'tick 0'
[System.Windows.Automation.AutomationProperties]::SetAutomationId($text, 'S5tick')
$panel.Children.Add($text) | Out-Null
$w.Content = $panel
$script:ticks = 0
$ticker = New-Object System.Windows.Threading.DispatcherTimer
$ticker.Interval = [TimeSpan]::FromMilliseconds($TickMs)
$ticker.Add_Tick({ $script:ticks++; $text.Text = "tick $script:ticks" })
$ticker.Start()
$closer = New-Object System.Windows.Threading.DispatcherTimer
$closer.Interval = [TimeSpan]::FromSeconds($Seconds)
$closer.Add_Tick({ $w.Close() })
$closer.Start()
[void]$w.ShowDialog()
