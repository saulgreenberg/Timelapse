param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
ClickEl (ById $w 'FirstFile'); Start-Sleep 1
SetText $w 'Note0' 'copyall'; ContextAction $procId $w 'Note0' 'Copy to all'; Start-Sleep 3
ClickEl (ById $w 'StepForward'); Start-Sleep 1; ClickEl (ById $w 'StepForward'); Start-Sleep 1
SetText $w 'Note0' 'fwd'; ContextAction $procId $w 'Note0' 'Copy forward to end'; Start-Sleep 3
