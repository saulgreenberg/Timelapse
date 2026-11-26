param([int]$procId)
. "$PSScriptRoot\common.ps1"
function Lines(){ @(Import-Csv "$env:TEMP\TimelapseUndoTiming.csv").Count }
$w=MainWin $procId; Front $w
for($i=1;$i -le 3;$i++){ SetText $w 'Behavior' "x$i"; $n=Lines; ContextAction $procId $w 'Behavior' 'Copy to all' | Out-Null
  for($k=0;$k -lt 120;$k++){ Start-Sleep 1; if(@(Import-Csv "$env:TEMP\TimelapseUndoTiming.csv" | Select -Skip $n | ? Operation -eq 'Copy to all').Count){ break } }; Start-Sleep 2 }
