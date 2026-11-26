# Opens a test copy in the given build (answering its start-up dialogs), runs the step script -Inner with the process ID,
# then closes Timelapse. TIMELAPSE_UNDO is set from -Undo ("" leaves it unset); timing is always on.
# Default template: the 100,000-file copy. Used for the Phase 1.5 (bulk operation) timing and checks.
param([string]$Exe, [string]$Inner, [string]$Undo = '', [string]$InnerArgs = '',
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
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\$Inner" $p.Id $InnerArgs 2>&1
$null = $p.CloseMainWindow(); Start-Sleep 10; if (-not $p.HasExited) { "did not exit"; Stop-Process -Id $p.Id -Force }
Remove-Item Env:TIMELAPSE_UNDO, Env:TIMELAPSE_UNDO_TIMING -ErrorAction SilentlyContinue
