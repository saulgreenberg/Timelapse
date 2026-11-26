param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
function Mark($m){ Add-Content "$env:TEMP\p13marks.txt" "$(Get-Date -Format 'HH:mm:ss.fff') $m" }
Remove-Item "$env:TEMP\p13marks.txt" -EA SilentlyContinue
Mark 'A type ab in Note0'
$note=FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $note; Start-Sleep -Milliseconds 300; Send '^a'; Send 'a'; Start-Sleep -Milliseconds 300; Send 'b'; Start-Sleep 1
Mark 'B two Species choices'
$combo=FieldAfterLabel $w 'Species' 'ComboBox'
foreach($k in 1,2){ ClickEl $combo; Start-Sleep -Milliseconds 600; $items=@(PopupItems $procId 'ControlType.ListItem' | ? { $_.Current.Name -and $_.Current.Name -notmatch 'ComboBoxItem' }); ClickEl $items[$k]; Start-Sleep -Milliseconds 800 }
Mark 'C back to Note0, type c'
$note=FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $note; Start-Sleep -Milliseconds 300; Send '{END}'; Send 'c'; Start-Sleep 1
Mark 'D type d without leaving'
Send 'd'; Start-Sleep 1
Mark 'E next file and back, type e'
ClickEl (ById $w 'StepForward'); Start-Sleep 1; ClickEl (ById $w 'StepBackwards'); Start-Sleep 1
$note=FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $note; Start-Sleep -Milliseconds 300; Send '{END}'; Send 'e'; Start-Sleep 1
Mark 'end'
