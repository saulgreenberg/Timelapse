param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
$combo=FieldAfterLabel $w 'Species' 'ComboBox'
for($i=0;$i -lt 20;$i++){
  ClickEl $combo; Start-Sleep -Milliseconds 500
  $items=@(PopupItems $procId 'ControlType.ListItem' | ? { $_.Current.Name -and $_.Current.Name -notmatch 'Separator' })
  if($i -eq 0){ "items: $(($items | % { $_.Current.Name }) -join '|')" }
  if($items.Count -lt 2){ "too few items"; Send '{ESC}'; break }
  ClickEl $items[$i % [Math]::Min($items.Count,6)]; Start-Sleep -Milliseconds 500
}
