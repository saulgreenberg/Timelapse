param([int]$procId,[string]$button)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; $d=Dialogs $procId $w | Select -First 1
$b = All $d | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.Button' -and $_.Current.Name -eq $button } | Select -First 1
if($b){ Front $d; ClickEl $b; "clicked $button in '$($d.Current.Name)'" } else { "no button $button" }
