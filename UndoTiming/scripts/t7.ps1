param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
$step=ById $w 'StepForward'; $copy=ById $w 'CopyPreviousValuesButton'
for($i=0;$i -lt 20;$i++){ ClickEl $step; Start-Sleep -Milliseconds 600; ClickEl $copy; Start-Sleep -Milliseconds 700 }
$ok=0
for($i=0;$i -lt 20;$i++){ ClickEl $step; Start-Sleep -Milliseconds 600; if(MenuClick $procId $w 'MenuItemEdit' 'MenuItemRestoreDefaults'){$ok++}; Start-Sleep -Milliseconds 700 }
"restore clicks: $ok"
