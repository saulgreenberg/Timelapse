param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId
All $w | ? { -not $_.Current.IsOffscreen -and $_.Current.BoundingRectangle.Y -gt 330 -and $_.Current.BoundingRectangle.Y -lt 1800 } | Group { "$($_.Current.ControlType.ProgrammaticName) $($_.Current.ClassName)" } | Sort Count -Desc | % { "$($_.Count)  $($_.Name)" } | Select -First 25
"sample:"; All $w | ? { -not $_.Current.IsOffscreen -and $_.Current.BoundingRectangle.Y -gt 400 -and $_.Current.BoundingRectangle.Y -lt 1800 -and $_.Current.BoundingRectangle.Width -gt 150 -and $_.Current.BoundingRectangle.Width -lt 1200 } | Select -First 8 | % { "{0} {1} '{2}' {3}" -f $_.Current.ControlType.ProgrammaticName,$_.Current.ClassName,$_.Current.Name,$_.Current.BoundingRectangle }
