param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
function PickSpecies($k){ $combo=FieldAfterLabel $w 'Species' 'ComboBox'; ClickEl $combo; Start-Sleep -Milliseconds 600; $items=@(PopupItems $procId 'ControlType.ListItem' | ? { $_.Current.Name -and $_.Current.Name -notmatch 'ComboBoxItem' }); ClickEl $items[$k]; Start-Sleep -Milliseconds 900 }
[W]::Click(540,630); Start-Sleep -Milliseconds 600
[W]::KeyDown(0x10); Start-Sleep -Milliseconds 150; [W]::Click(3324,630); Start-Sleep -Milliseconds 150; [W]::KeyUp(0x10); Start-Sleep 1
PickSpecies 1; PickSpecies 2
[W]::Click(540,1140); Start-Sleep 1
PickSpecies 3
