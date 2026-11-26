# Opens the 100,000-file copy in the given build (answering its two start-up dialogs), runs Copy to all 3 times on Behavior,
# and reports private memory before and after. TIMELAPSE_UNDO is set from -Undo ("" leaves it unset).
param([string]$Exe,[string]$Undo,[string]$Label='Behavior',[int]$Times=3)
$ss="$PSScriptRoot"
$env:TIMELAPSE_UNDO_TIMING="1"; if($Undo){ $env:TIMELAPSE_UNDO=$Undo } else { Remove-Item Env:TIMELAPSE_UNDO -EA SilentlyContinue }
$p=Start-Process $Exe -ArgumentList '"C:\Users\saulg\Desktop\TestSets\UndoTiming100k\TacInfra_ORPI.tdb"' -PassThru
for($i=0;$i -lt 60;$i++){ Start-Sleep 3
  $t=(Get-Process -Id $p.Id).MainWindowTitle; if($t -match 'ddb\)'){ break }
  $d=powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\dlg.ps1" $p.Id 2>$null | Select -First 1
  if($d -match 'Update your template'){ powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\clickdlg.ps1" $p.Id 'No' | Out-Null }
  elseif($d -match 'could not be found'){ powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\clickdlg.ps1" $p.Id 'OK' | Out-Null } }
Start-Sleep 5
"memory before: $([math]::Round((Get-Process -Id $p.Id).PrivateMemorySize64/1MB)) MB"
@"
param([int]`$procId)
. "`$PSScriptRoot\common.ps1"
function Lines(){ @(Import-Csv "`$env:TEMP\TimelapseUndoTiming.csv").Count }
`$w=MainWin `$procId; Front `$w
for(`$i=1;`$i -le $Times;`$i++){ SetText `$w '$Label' "x`$i"; `$n=Lines; ContextAction `$procId `$w '$Label' 'Copy to all' | Out-Null
  for(`$k=0;`$k -lt 120;`$k++){ Start-Sleep 1; if(@(Import-Csv "`$env:TEMP\TimelapseUndoTiming.csv" | Select -Skip `$n | ? Operation -eq 'Copy to all').Count){ break } }; Start-Sleep 2 }
"@ | Set-Content "$ss\copyall100k_inner.ps1"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\copyall100k_inner.ps1" $p.Id 2>&1 | Select -Last 3
"memory after: $([math]::Round((Get-Process -Id $p.Id).PrivateMemorySize64/1MB)) MB"
$null=$p.CloseMainWindow(); Start-Sleep 8; if(-not $p.HasExited){ "did not exit" }
