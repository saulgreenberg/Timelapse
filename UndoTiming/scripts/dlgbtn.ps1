param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; $d=Dialogs $procId $w | Select -First 1
All $d | ? { $_.Current.ControlType.ProgrammaticName -in 'ControlType.Button','ControlType.CheckBox','ControlType.RadioButton' } | % { "{0}: '{1}' enabled={2}" -f $_.Current.ControlType.ProgrammaticName,$_.Current.Name,$_.Current.IsEnabled }
