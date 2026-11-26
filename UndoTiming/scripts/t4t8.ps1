param([int]$procId)
. "$PSScriptRoot\common.ps1"
function Lines(){ @(Import-Csv "$env:TEMP\TimelapseUndoTiming.csv").Count }
function WaitFor([string]$op,[int]$before,[int]$timeout=120){ for($t=0;$t -lt $timeout;$t++){ Start-Sleep 1; if(@(Import-Csv "$env:TEMP\TimelapseUndoTiming.csv" | Select -Skip $before | ? Operation -eq $op).Count){ return $true } }; return $false }
$w=MainWin $procId; Front $w; Send '{ESC}'
"memory before T4: $([math]::Round((Get-Process -Id $procId).PrivateMemorySize64/1MB)) MB"
for($i=1;$i -le 3;$i++){ SetText $w 'Behavior' "big$i"; $n=Lines; ContextAction $procId $w 'Behavior' 'Copy to all'; "done: $(WaitFor 'Copy to all' $n)"; Start-Sleep 2 }
"memory after T4: $([math]::Round((Get-Process -Id $procId).PrivateMemorySize64/1MB)) MB"
ClickEl (ById $w 'MenuItemSelect'); Start-Sleep -Milliseconds 700
$items = PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.Name -match 'efresh|eselect' }
"select items: $(($items | % { "$($_.Current.Name)=$($_.Current.AutomationId)" }) -join ' ; ')"; Send '{ESC}'; Start-Sleep -Milliseconds 400; Send '{ESC}'
$rid = ($items | Select -First 1).Current.AutomationId
for($i=1;$i -le 5;$i++){ $n=Lines; [void](MenuClick $procId $w 'MenuItemSelect' $rid); "reselect $i done: $(WaitFor 'Select and show files' $n)"; Start-Sleep 2 }
