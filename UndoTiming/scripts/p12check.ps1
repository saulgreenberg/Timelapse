param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
# Note0: clear it, then type Moose (5 keystrokes)
$note=FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $note; Start-Sleep -Milliseconds 300; Send '^a'; Send '{DEL}'; Start-Sleep -Milliseconds 400
foreach($ch in 'Moose'.ToCharArray()){ Send "$ch"; Start-Sleep -Milliseconds 250 }
Start-Sleep 1
# Species: two choices
$combo=FieldAfterLabel $w 'Species' 'ComboBox'
foreach($k in 1,2){ ClickEl $combo; Start-Sleep -Milliseconds 600; $items=@(PopupItems $procId 'ControlType.ListItem' | ? { $_.Current.Name -and $_.Current.Name -notmatch 'ComboBoxItem' }); ClickEl $items[$k]; Start-Sleep -Milliseconds 800 }
# Flag0 once
ClickEl (FieldAfterLabel $w 'Flag0' 'CheckBox'); Start-Sleep -Milliseconds 800
# DateTime: up twice
$dt=FieldAfterLabel $w 'DateTime' 'TextBox'; ClickEl $dt; Start-Sleep -Milliseconds 400; Send '{HOME}'; foreach($k in 1,2){ Send '{UP}'; Start-Sleep -Milliseconds 600 }
Start-Sleep 1
$dt0=FieldAfterLabel $w 'DateTime_0' 'TextBox'; ClickEl $dt0; Start-Sleep -Milliseconds 400; Send '{HOME}'; foreach($k in 1,2){ Send '{UP}'; Start-Sleep -Milliseconds 600 }
Start-Sleep 1
# Next file, then type in Note0 again
ClickEl (ById $w 'StepForward'); Start-Sleep 1
$note=FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $note; Start-Sleep -Milliseconds 300; Send '^a'; Send 'Elk'; Start-Sleep 1

