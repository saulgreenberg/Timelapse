param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=$null; for($i=0;$i -lt 40;$i++){ $w=MainWin $procId; if($w -and (ById $w 'DataEntryControls') -and (FieldAfterLabel $w 'Note0' 'TextBox')){ break }; Start-Sleep 1 }
Start-Sleep 2; Front $w
ClickEl (ById $w 'FirstFile'); Start-Sleep 1; for($i=0;$i -lt 5;$i++){ ClickEl (ById $w 'StepForward'); Start-Sleep -Milliseconds 700 }
"--QP $(Get-Date -Format HH:mm:ss.fff)"
[void](MenuClick $procId $w 'MenuItemEdit' 'MenuItemShowQuickPasteWindow'); Start-Sleep 1
$q=$w.FindAll($TS::Children,$C::TrueCondition) | ? { $_.Current.Name -eq 'Quick Paste' } | Select -First 1
$entry = All $q | ? { $_.Current.Name -eq 'Test QP' } | Select -First 1
ClickEl $entry; Start-Sleep 2
"--Copy previous $(Get-Date -Format HH:mm:ss.fff)"
ClickEl (ById $w 'StepForward'); Start-Sleep 1; ClickEl (ById $w 'CopyPreviousValuesButton'); Start-Sleep 2
"--Restore defaults $(Get-Date -Format HH:mm:ss.fff)"
[void](MenuClick $procId $w 'MenuItemEdit' 'MenuItemRestoreDefaults'); Start-Sleep 3
