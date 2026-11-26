param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=$null; for($i=0;$i -lt 40;$i++){ $w=MainWin $procId; if($w -and (FieldAfterLabel $w 'Note0' 'TextBox')){ break }; Start-Sleep 1 }
Start-Sleep 2; Front $w
$step=ById $w 'StepForward'; $first=ById $w 'FirstFile'
for($i=0;$i -lt 30;$i++){ if(($i % 18) -eq 0){ ClickEl $first; Start-Sleep -Milliseconds 600 } else { ClickEl $step; Start-Sleep -Milliseconds 600 }
  # Give the file some non-default values first, so Restore defaults has fields to change
  $tb=FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $tb; Start-Sleep -Milliseconds 200; Send '{END}'; Send 'x'; Start-Sleep -Milliseconds 400
  [void](MenuClick $procId $w 'MenuItemEdit' 'MenuItemRestoreDefaults'); Start-Sleep -Milliseconds 900 }
