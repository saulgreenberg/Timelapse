param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId
foreach($l in 'Note0','Note1'){ $tb=FieldAfterLabel $w $l 'TextBox'; "$l value='$($tb.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value)' rect=$($tb.Current.BoundingRectangle) focus=$($tb.Current.HasKeyboardFocus)" }
$f=FieldAfterLabel $w 'Flag0' 'CheckBox'; "Flag0 state=$($f.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState) rect=$($f.Current.BoundingRectangle)"
"status: " + ((All (ById $w 'StatusBar') | % { $_.Current.Name }) -join ' ')
