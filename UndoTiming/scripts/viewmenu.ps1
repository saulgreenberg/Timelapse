param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
ClickEl (ById $w 'MenuItemView'); Start-Sleep -Milliseconds 700
PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.AutomationId -notmatch '^MenuItem(Edit|Options|View|Select|Sort|Recognitions|Window|Help)$' -and $_.Current.Name -ne 'File' } | % { "{0} | id={1}" -f $_.Current.Name,$_.Current.AutomationId }
Send '{ESC}'
