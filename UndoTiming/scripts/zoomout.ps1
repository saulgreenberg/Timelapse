param([int]$procId,[int]$n)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
for($i=0;$i -lt $n;$i++){ [void](MenuClick $procId $w 'MenuItemView' 'MenuItemZoomOut'); Start-Sleep 2 }
