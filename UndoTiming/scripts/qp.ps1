param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
[void](MenuClick $procId $w 'MenuItemEdit' 'MenuItemShowQuickPasteWindow'); Start-Sleep 1
$cond=New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty,$procId)
$AE::RootElement.FindAll($TS::Children,$cond) | % { "WINDOW: '$($_.Current.Name)' id=$($_.Current.AutomationId)" }
$q = $AE::RootElement.FindAll($TS::Children,$cond) | ? { $_.Current.Name -match 'QuickPaste' } | Select -First 1
if(-not $q){ $q = $w.FindAll($TS::Children,$C::TrueCondition) | ? { $_.Current.Name -match 'QuickPaste' } | Select -First 1 }
if($q){ $q.FindAll($TS::Descendants,$C::TrueCondition) | ? { -not $_.Current.IsOffscreen } | % { "{0} '{1}' id={2} rect={3}" -f $_.Current.ControlType.ProgrammaticName,$_.Current.Name,$_.Current.AutomationId,$_.Current.BoundingRectangle } | Select -First 40 }
