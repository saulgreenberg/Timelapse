# A/B timing of Restore defaults on the scratch SSD copy: -Reps times, moving to the next file each time.
# Usage: restoreab.ps1 -Exe <Timelapse.exe> -Tdb <template> -Undo 1|0 -Reps 30
param([string]$Exe, [string]$Tdb, [string]$Undo, [int]$Reps = 30)
$env:TIMELAPSE_UNDO_TIMING = "1"; $env:TIMELAPSE_UNDO = $Undo
$p = Start-Process $Exe -ArgumentList "`"$Tdb`"" -PassThru
@"
param([int]`$procId)
. "`$PSScriptRoot\common.ps1"
`$w=`$null; for(`$i=0;`$i -lt 40;`$i++){ `$w=MainWin `$procId; if(`$w -and (FieldAfterLabel `$w 'Note0' 'TextBox')){ break }; Start-Sleep 1 }
Start-Sleep 2; Front `$w
`$step=ById `$w 'StepForward'; `$first=ById `$w 'FirstFile'
for(`$i=0;`$i -lt $Reps;`$i++){ if((`$i % 18) -eq 0){ ClickEl `$first; Start-Sleep -Milliseconds 600 } else { ClickEl `$step; Start-Sleep -Milliseconds 600 }
  # Give the file some non-default values first, so Restore defaults has fields to change
  `$tb=FieldAfterLabel `$w 'Note0' 'TextBox'; ClickEl `$tb; Start-Sleep -Milliseconds 200; Send '{END}'; Send 'x'; Start-Sleep -Milliseconds 400
  [void](MenuClick `$procId `$w 'MenuItemEdit' 'MenuItemRestoreDefaults'); Start-Sleep -Milliseconds 900 }
"@ | Set-Content "$PSScriptRoot\restoreab_inner.ps1"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$PSScriptRoot\restoreab_inner.ps1" $p.Id 2>&1 | Select-Object -Last 2
$null = $p.CloseMainWindow(); Start-Sleep 6; if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
Remove-Item Env:TIMELAPSE_UNDO, Env:TIMELAPSE_UNDO_TIMING -ErrorAction SilentlyContinue
