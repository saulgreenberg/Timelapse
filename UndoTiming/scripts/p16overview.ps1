# P1.6 check in the Overview: set Species on 4 selected files, undo, and compare the database. Scratch test copy only.
# Usage: p16overview.ps1 <process id> <path to TimelapseData.ddb>
param([int]$procId, [string]$Ddb)
. "$PSScriptRoot\common.ps1"
function Db([string]$sql) { python -I -c "import sqlite3,sys;c=sqlite3.connect('file:'+sys.argv[1].replace(chr(92),'/')+'?mode=ro',uri=True);print('|'.join(str(r) for r in c.execute(sys.argv[2]).fetchall()))" $Ddb $sql }
Add-Type 'using System;using System.Runtime.InteropServices;public static class WHO{[DllImport("user32.dll")]public static extern void mouse_event(uint f,uint x,uint y,int d,UIntPtr e);}'

$w = MainWin $procId; Front $w
ClickEl (ById $w 'FirstFile'); Start-Sleep 1
# Ctrl+scroll over the image to show the Overview
[void][W]::SetCursorPos(1350, 1050); Start-Sleep -Milliseconds 300
[W]::KeyDown(0x11); for ($i = 0; $i -lt 3; $i++) { [WHO]::mouse_event(0x0800, 0, 0, -120, [UIntPtr]::Zero); Start-Sleep -Milliseconds 900 }; [W]::KeyUp(0x11)
Start-Sleep 3
# Select the first 4 cells (first row of the 4-column grid)
[W]::Click(540, 630); Start-Sleep -Milliseconds 600
[W]::KeyDown(0x10); Start-Sleep -Milliseconds 150; [W]::Click(3324, 630); Start-Sleep -Milliseconds 150; [W]::KeyUp(0x10); Start-Sleep 1

$before = Db "select Id,Species from DataTable order by Id"
$combo = FieldAfterLabel $w 'Species' 'ComboBox'; ClickEl $combo; Start-Sleep -Milliseconds 600
$items = @(PopupItems $procId 'ControlType.ListItem' | Where-Object { $_.Current.Name -and $_.Current.Name -notmatch 'ComboBoxItem' })
ClickEl ($items | Where-Object { $_.Current.Name -eq 'Moose' } | Select-Object -First 1); Start-Sleep 1.5
$during = Db "select count(*) from DataTable where Species='Moose'"
Send '^z'; Start-Sleep 2
$after = Db "select Id,Species from DataTable order by Id"
$shown = (FieldAfterLabel $w 'Species' 'ComboBox').Current.Name
if ($after -eq $before) { "PASS  Overview: Species set to Moose on $during file(s), and Ctrl+Z restored every file's own value" } else { "FAIL  Overview undo: before $before / after $after" }
"Species field shows '$shown' after undo"
