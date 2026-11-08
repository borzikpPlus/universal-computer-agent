# Spike S22 fixture: a WinForms window (Win32 controls, reached through UI Automation's Win32 proxies) with a text box,
# a button and a check box, each named for UI Automation. The button counts its clicks in the label, so a bench can tell
# an Invoke that worked. -Front makes a plain "user" window instead (it only has to be in front and take the focus).
# -TopMostMs N (spike S9): the window starts topmost, like an app's splash screen, and drops to normal after N ms.
# -TickMs N (spike S5): a label's text changes every N ms by itself, a change for a signal logger to catch.
# The window closes itself after -Seconds (a bench that dies leaves nothing behind for long).
param([string]$Title = "UCA S22 fixture", [switch]$Front, [int]$X = 120, [int]$Y = 120, [int]$Seconds = 600, [int]$TopMostMs = 0, [int]$TickMs = 0, [int]$W = 420, [int]$H = 220)
Add-Type -AssemblyName System.Windows.Forms
$f = New-Object System.Windows.Forms.Form
$f.Text = $Title
$f.StartPosition = 'Manual'
$f.Location = New-Object System.Drawing.Point($X, $Y)
$f.Size = New-Object System.Drawing.Size($W, $H)
if (-not $Front) {
    $text = New-Object System.Windows.Forms.TextBox
    $text.Name = 'S22 text'; $text.AccessibleName = 'S22 text'
    $text.Location = New-Object System.Drawing.Point(10, 10); $text.Width = 380
    $button = New-Object System.Windows.Forms.Button
    $button.Text = 'S22 button'; $button.AccessibleName = 'S22 button'
    $button.Location = New-Object System.Drawing.Point(10, 45); $button.Width = 120
    $check = New-Object System.Windows.Forms.CheckBox
    $check.Text = 'S22 check'; $check.AccessibleName = 'S22 check'
    $check.Location = New-Object System.Drawing.Point(150, 48)
    $label = New-Object System.Windows.Forms.Label
    $label.Name = 'S22clicks'; $label.Text = 'clicks 0' # its UIA name is its text; found by AutomationId (Name)
    $label.Location = New-Object System.Drawing.Point(10, 85); $label.Width = 200
    $script:clicks = 0
    $button.Add_Click({ $script:clicks++; $label.Text = "clicks $script:clicks" })
    $f.Controls.AddRange(@($text, $button, $check, $label))
}
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = $Seconds * 1000
$timer.Add_Tick({ $f.Close() })
$timer.Start()
if ($TopMostMs -gt 0) {
    $f.TopMost = $true
    $splash = New-Object System.Windows.Forms.Timer
    $splash.Interval = $TopMostMs
    $splash.Add_Tick({ $f.TopMost = $false; $splash.Stop() })
    $splash.Start()
}
if ($TickMs -gt 0) {
    $tickLabel = New-Object System.Windows.Forms.Label
    $tickLabel.Name = 'S5tick'; $tickLabel.Text = 'tick 0'
    $tickLabel.Location = New-Object System.Drawing.Point(10, 120); $tickLabel.Width = 200
    $f.Controls.Add($tickLabel)
    $script:ticks = 0
    $ticker = New-Object System.Windows.Forms.Timer
    $ticker.Interval = $TickMs
    $ticker.Add_Tick({ $script:ticks++; $tickLabel.Text = "tick $script:ticks" })
    $ticker.Start()
}
[void]$f.ShowDialog()
