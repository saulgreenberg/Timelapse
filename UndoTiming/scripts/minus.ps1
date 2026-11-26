param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
ClickEl (ById $w 'Thumb'); Start-Sleep -Milliseconds 400
for($i=0;$i -lt 3;$i++){ Send '-'; Start-Sleep 2 }
