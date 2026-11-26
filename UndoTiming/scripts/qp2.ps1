param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId
$w.FindAll($TS::Children,$C::TrueCondition) | % { "CHILD: {0} '{1}' id={2} class={3}" -f $_.Current.ControlType.ProgrammaticName,$_.Current.Name,$_.Current.AutomationId,$_.Current.ClassName }
All $w | ? { $_.Current.Name -match 'Quick|New' -or $_.Current.AutomationId -match 'Quick' } | % { "{0} '{1}' id={2} off={3} rect={4}" -f $_.Current.ControlType.ProgrammaticName,$_.Current.Name,$_.Current.AutomationId,$_.Current.IsOffscreen,$_.Current.BoundingRectangle } | Select -First 30
