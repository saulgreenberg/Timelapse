# Opens a large test copy in the given build (answering its start-up dialogs), runs Copy to all -Times times on the Note field
# -Label, then Select > Refresh the current selection -Reselects times, and reports private memory before and after.
# TIMELAPSE_UNDO is set from -Undo ("" leaves it unset). Default template: the 100,000-file copy.
param([string]$Exe, [string]$Undo, [string]$Label = 'Behavior', [int]$Times = 3, [int]$Reselects = 0,
      [string]$Tdb = 'C:\Users\saulg\Desktop\TestSets\UndoTiming100k\TacInfra_ORPI.tdb')
$ss = "$PSScriptRoot"
$env:TIMELAPSE_UNDO_TIMING = "1"; if ($Undo) { $env:TIMELAPSE_UNDO = $Undo } else { Remove-Item Env:TIMELAPSE_UNDO -ErrorAction SilentlyContinue }
$p = Start-Process $Exe -ArgumentList "`"$Tdb`"" -PassThru
for ($i = 0; $i -lt 200; $i++) { Start-Sleep 3
    $t = (Get-Process -Id $p.Id).MainWindowTitle; if ($t -match 'ddb\)') { break }
    $d = powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\dlg.ps1" $p.Id 2>$null | Select-Object -First 1
    if ($d -match 'Update your template') { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\clickdlg.ps1" $p.Id 'No' | Out-Null }
    elseif ($d -match 'could not be found') { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\clickdlg.ps1" $p.Id 'OK' | Out-Null }
    elseif ($d) { "Unexpected dialog: $d" } }
Start-Sleep 5
"memory before: $([math]::Round((Get-Process -Id $p.Id).PrivateMemorySize64/1MB)) MB"
@"
param([int]`$procId)
. "`$PSScriptRoot\common.ps1"
function Lines(){ @(Import-Csv "`$env:TEMP\TimelapseUndoTiming.csv").Count }
function WaitFor([string]`$op,[int]`$before){ for(`$k=0;`$k -lt 300;`$k++){ Start-Sleep 1; if(@(Import-Csv "`$env:TEMP\TimelapseUndoTiming.csv" | Select-Object -Skip `$before | Where-Object Operation -eq `$op).Count){ return } } }
# Wait until the data entry field exists (a large set can still be finishing its load when the title already shows the database)
`$w=`$null; for(`$k=0;`$k -lt 180;`$k++){ `$w=MainWin `$procId; if(`$w -and (FieldAfterLabel `$w '$Label' 'TextBox')){ break }; Start-Sleep 1 }
Start-Sleep 3; Front `$w
for(`$i=1;`$i -le $Times;`$i++){ SetText `$w '$Label' "x`$i"; `$n=Lines; ContextAction `$procId `$w '$Label' 'Copy to all' | Out-Null; WaitFor 'Copy to all' `$n; Start-Sleep 2 }
for(`$i=1;`$i -le $Reselects;`$i++){ `$n=Lines; [void](MenuClick `$procId `$w 'MenuItemSelect' 'MenuItemSelectReselect'); WaitFor 'Select and show files' `$n; Start-Sleep 2 }
"@ | Set-Content "$ss\copyall100k_inner.ps1"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\copyall100k_inner.ps1" $p.Id 2>&1 | Select-Object -Last 3
"memory after: $([math]::Round((Get-Process -Id $p.Id).PrivateMemorySize64/1MB)) MB"
$null = $p.CloseMainWindow(); Start-Sleep 10; if (-not $p.HasExited) { "did not exit"; Stop-Process -Id $p.Id -Force }
Remove-Item Env:TIMELAPSE_UNDO, Env:TIMELAPSE_UNDO_TIMING -ErrorAction SilentlyContinue
