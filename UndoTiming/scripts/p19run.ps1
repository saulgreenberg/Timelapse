# P1.9 after-timing: runs the baseline tests T1-T8 in one go, with TIMELAPSE_UNDO set to -Undo (1 = on, 0 = off).
# Part 1 (T1, T5, T6, T7, T3, T2) on the Rundelview copy (D:\Rundelview-UndoTimingCopy, images via a junction).
# Part 2 (T4, T8) on the 100,000-file copy, through copyall100k-style launching (answers its start-up dialogs).
# Usage: p19run.ps1 -Exe <Timelapse.exe> -Undo 1|0
param([string]$Exe, [string]$Undo)
$ss = $PSScriptRoot
function Run([string]$script, [int]$procId) { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\$script" $procId 2>&1 | Select-Object -Last 3 }
function WaitReady([System.Diagnostics.Process]$p) {
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep 3
        $t = (Get-Process -Id $p.Id).MainWindowTitle
        if ($t -match 'ddb\)') { return }
        $d = powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\dlg.ps1" $p.Id 2>$null | Select-Object -First 1
        if ($d -match 'Update your template') { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\clickdlg.ps1" $p.Id 'No' | Out-Null }
        elseif ($d -match 'could not be found') { powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\clickdlg.ps1" $p.Id 'OK' | Out-Null }
    }
}
$env:TIMELAPSE_UNDO_TIMING = "1"; $env:TIMELAPSE_UNDO = $Undo

# Part 1: Rundelview copy
$p = Start-Process $Exe -ArgumentList '"D:\Rundelview-UndoTimingCopy\TimelapseTemplate.tdb"' -PassThru
WaitReady $p; Start-Sleep 5
"T1"; Run 't1.ps1' $p.Id; Run 't1choice.ps1' $p.Id
"T5 T6"; Run 't5t6.ps1' $p.Id
"T7"; Run 't7.ps1' $p.Id; Run 'qp.ps1' $p.Id | Out-Null; Run 't7qp.ps1' $p.Id
"T3"; Run 't3.ps1' $p.Id
"T2"
Add-Type 'using System;using System.Runtime.InteropServices;public static class WHR{[DllImport("user32.dll")]public static extern bool SetProcessDPIAware();[DllImport("user32.dll")]public static extern bool SetCursorPos(int x,int y);[DllImport("user32.dll")]public static extern void mouse_event(uint f,uint x,uint y,int d,UIntPtr e);[DllImport("user32.dll")]public static extern void keybd_event(byte vk,byte sc,uint f,UIntPtr e);}'
[void][WHR]::SetProcessDPIAware(); [void][WHR]::SetCursorPos(1350, 1050); Start-Sleep -Milliseconds 300
[WHR]::keybd_event(0x11, 0, 0, [UIntPtr]::Zero); for ($i = 0; $i -lt 9; $i++) { [WHR]::mouse_event(0x0800, 0, 0, -120, [UIntPtr]::Zero); Start-Sleep -Milliseconds 900 }; [WHR]::keybd_event(0x11, 0, 2, [UIntPtr]::Zero)
Start-Sleep 3
Run 't2.ps1' $p.Id
$null = $p.CloseMainWindow(); Start-Sleep 8; if (-not $p.HasExited) { "Rundelview copy did not exit"; Stop-Process -Id $p.Id -Force }

# Part 2: 100,000-file copy
$p = Start-Process $Exe -ArgumentList '"C:\Users\saulg\Desktop\TestSets\UndoTiming100k\TacInfra_ORPI.tdb"' -PassThru
WaitReady $p; Start-Sleep 5
"T4 T8"; powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$ss\t4t8.ps1" $p.Id 2>&1 | Select-Object -Last 12
$null = $p.CloseMainWindow(); Start-Sleep 8; if (-not $p.HasExited) { "100k copy did not exit"; Stop-Process -Id $p.Id -Force }
Remove-Item Env:TIMELAPSE_UNDO, Env:TIMELAPSE_UNDO_TIMING -ErrorAction SilentlyContinue
