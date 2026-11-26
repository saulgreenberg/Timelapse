param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
for($i=1;$i -le 5;$i++){ SetText $w 'Note0' "all$i"; ContextAction $procId $w 'Note0' 'Copy to all'; Start-Sleep 4 }
ClickEl (ById $w 'FirstFile'); Start-Sleep 1
for($i=1;$i -le 5;$i++){ SetText $w 'Note0' "fwd$i"; ContextAction $procId $w 'Note0' 'Copy forward to end'; Start-Sleep 4 }
