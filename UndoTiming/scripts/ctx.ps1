param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
$dec=ById $w 'DataEntryControls'
$label = All $dec | ? { $_.Current.ClassName -eq 'Text' -and $_.Current.Name -eq 'Note0' } | Select -First 1
$x,$y=Center $label; [W]::RClick($x,$y); Start-Sleep -Milliseconds 800
PopupItems $procId 'ControlType.MenuItem' | % { "{0} | id={1} | enabled={2}" -f $_.Current.Name,$_.Current.AutomationId,$_.Current.IsEnabled }
Send '{ESC}'
