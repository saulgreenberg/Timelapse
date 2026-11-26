param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
"zoom: $(MenuClick $procId $w 'MenuItemView' 'MenuItemZoomOut')"; Start-Sleep 3
$cells = All $w | ? { $_.Current.ClassName -match 'ThumbnailInCell' -and -not $_.Current.IsOffscreen }
"cells: $(@($cells).Count)"; $cells | Select -First 3 | % { "{0} {1}" -f $_.Current.ClassName,$_.Current.BoundingRectangle }
$cells | Select -Last 1 | % { "last {0}" -f $_.Current.BoundingRectangle }
All $w | ? { $_.Current.ClassName -match 'Thumbnail' } | Group { $_.Current.ClassName } | % { "$($_.Count) $($_.Name)" }
