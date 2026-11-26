param([int]$procId)
. "$PSScriptRoot\common.ps1"
function Lines(){ @(Import-Csv "$env:TEMP\TimelapseUndoTiming.csv").Count }
function WaitFor([string]$op,[int]$before){ for($k=0;$k -lt 300;$k++){ Start-Sleep 1; if(@(Import-Csv "$env:TEMP\TimelapseUndoTiming.csv" | Select-Object -Skip $before | Where-Object Operation -eq $op).Count){ return } } }
# Wait until the data entry field exists (a large set can still be finishing its load when the title already shows the database)
$w=$null; for($k=0;$k -lt 180;$k++){ $w=MainWin $procId; if($w -and (FieldAfterLabel $w 'Initials' 'TextBox')){ break }; Start-Sleep 1 }
Start-Sleep 3; Front $w
for($i=1;$i -le 3;$i++){ SetText $w 'Initials' "x$i"; $n=Lines; ContextAction $procId $w 'Initials' 'Copy to all' | Out-Null; WaitFor 'Copy to all' $n; Start-Sleep 2 }
for($i=1;$i -le 3;$i++){ $n=Lines; [void](MenuClick $procId $w 'MenuItemSelect' 'MenuItemSelectReselect'); WaitFor 'Select and show files' $n; Start-Sleep 2 }
