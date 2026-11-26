# Lists what automation sees of the counter controls and the image canvas (for writing markercheck.ps1)
param([int]$procId)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$w = WaitLoaded $procId
All (ById $w 'DataEntryControls') | ? { $_.Current.Name -match 'Counter' -or $_.Current.ClassName -match 'Radio|Counter|IntegerUpDown' } |
  % { "{0} class={1} id={2} name='{3}' rect={4}" -f $_.Current.ControlType.ProgrammaticName, $_.Current.ClassName, $_.Current.AutomationId, $_.Current.Name, $_.Current.BoundingRectangle }
$c = ById $w 'MarkableCanvas'; "canvas: $(if($c){$c.Current.BoundingRectangle}else{'not found'})"
$img = All $w | ? { $_.Current.ClassName -eq 'Image' } | Select -First 3 | % { "image: id=$($_.Current.AutomationId) rect=$($_.Current.BoundingRectangle)" }; $img
