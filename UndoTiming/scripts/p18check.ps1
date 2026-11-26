# P1.8 check: an operation that isn't undoable (duplicating a record) clears the history. Scratch test copy only.
# Usage: p18check.ps1 <process id> <path to TimelapseData.ddb>
param([int]$procId, [string]$Ddb)
. "$PSScriptRoot\common.ps1"
function Db([string]$sql) { python -I -c "import sqlite3,sys;c=sqlite3.connect('file:'+sys.argv[1].replace(chr(92),'/')+'?mode=ro',uri=True);print('|'.join(str(r) for r in c.execute(sys.argv[2]).fetchall()))" $Ddb $sql }
function UndoMenu() {
    ClickEl (ById $w 'MenuItemEdit'); Start-Sleep -Milliseconds 700
    $u = PopupItems $procId 'ControlType.MenuItem' | Where-Object { $_.Current.AutomationId -eq 'MenuItemUndo' } | Select-Object -First 1
    $text = "Undo='$($u.Current.Name)' enabled=$($u.Current.IsEnabled)"
    Send '{ESC}'; Start-Sleep -Milliseconds 300; Send '{ESC}'; Start-Sleep -Milliseconds 300
    return $text }
function Toast() {
    $nameCond = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, 'Operation is not undoable')
    $pidCond = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)
    @($AE::RootElement.FindAll($TS::Children, $pidCond) | ForEach-Object { $_.FindAll($TS::Descendants, $nameCond) }).Count }

$w = $null; for ($i = 0; $i -lt 40; $i++) { $w = MainWin $procId; if ($w -and (FieldAfterLabel $w 'Note0' 'TextBox')) { break }; Start-Sleep 1 }
Start-Sleep 2; Front $w
ClickEl (ById $w 'FirstFile'); Start-Sleep 1
$tb = FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $tb; Start-Sleep -Milliseconds 300; Send '{END}'; Send 'D'; Start-Sleep 1
ClickEl (ById $w 'Thumb'); Start-Sleep -Milliseconds 300
$m1 = UndoMenu
$rows1 = Db "select count(*) from DataTable"
[void](MenuClick $procId $w 'MenuItemEdit' 'MenuItemDuplicateRecordUsingCurrentValues'); Start-Sleep 3
$rows2 = Db "select count(*) from DataTable"
$m2 = UndoMenu
$notesBefore = Db "select Id,Note0 from DataTable order by Id"
ClickEl (ById $w 'Thumb'); Start-Sleep -Milliseconds 300
Send '^z'; Start-Sleep -Milliseconds 600
$toast = Toast
Start-Sleep 2
$notesAfter = Db "select Id,Note0 from DataTable order by Id"
"after edit: $m1"
"rows $rows1 -> $rows2 after duplicating; after duplicate: $m2"
if ($m1 -match 'enabled=True' -and $m2 -match "Undo='Undo' enabled=False") { "PASS  the duplicate (not undoable) greyed out Undo" } else { "FAIL  menu state" }
if ($toast -gt 0 -and $notesBefore -eq $notesAfter) { "PASS  Ctrl+Z then showed 'Operation is not undoable' and changed nothing" } else { "FAIL  toast=$toast, data changed=$($notesBefore -ne $notesAfter)" }
