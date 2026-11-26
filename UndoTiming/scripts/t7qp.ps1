param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
$q=$w.FindAll($TS::Children,$C::TrueCondition) | ? { $_.Current.Name -eq 'Quick Paste' } | Select -First 1
$entry = All $q | ? { $_.Current.Name -eq 'QuickPaste #1' } | Select -First 1
$step=ById $w 'StepForward'
for($i=0;$i -lt 20;$i++){ ClickEl $step; Start-Sleep -Milliseconds 600; ClickEl $entry; Start-Sleep -Milliseconds 800 }
