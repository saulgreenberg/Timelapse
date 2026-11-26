param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
[W]::Click(240,450); Start-Sleep -Milliseconds 800
[W]::KeyDown(0x10); Start-Sleep -Milliseconds 200; [W]::Click(3390,1470); Start-Sleep -Milliseconds 200; [W]::KeyUp(0x10); Start-Sleep 1
$combo=FieldAfterLabel $w 'Species' 'ComboBox'
for($i=0;$i -lt 20;$i++){
  ClickEl $combo; Start-Sleep -Milliseconds 600
  $items=@(PopupItems $procId 'ControlType.ListItem' | ? { $_.Current.Name -and $_.Current.Name -notmatch 'ComboBoxItem' })
  if($items.Count -lt 2){ "too few items ($($items.Count))"; Send '{ESC}'; break }
  ClickEl $items[$i % [Math]::Min($items.Count,6)]; Start-Sleep -Milliseconds 900 }
