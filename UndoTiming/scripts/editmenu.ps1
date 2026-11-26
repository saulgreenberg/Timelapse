param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
$edit=$w.FindFirst($TS::Descendants,(New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty,'MenuItemEdit')))
ClickEl $edit; Start-Sleep -Milliseconds 700
PopupItems $procId 'ControlType.MenuItem' | % { "{0} | id={1} | enabled={2}" -f $_.Current.Name,$_.Current.AutomationId,$_.Current.IsEnabled }
$rd = PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.Name -match 'Restore' } | Select -First 1
if($rd){ ClickEl $rd; Start-Sleep -Milliseconds 700; "--- after opening restore:"; PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.Name -match 'efault' } | % { "{0} | id={1}" -f $_.Current.Name,$_.Current.AutomationId } }
Send '{ESC}'; Start-Sleep -Milliseconds 200; Send '{ESC}'; Send '{ESC}'
