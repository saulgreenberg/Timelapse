# P1.6/P1.7 check: undo and redo in the running app, comparing the database after each action.
# Run on the scratch test copy only. Usage: p16check.ps1 <process id> <path to TimelapseData.ddb>
param([int]$procId, [string]$Ddb)
. "$PSScriptRoot\common.ps1"

function Db([string]$sql) { python -I -c "import sqlite3,sys;c=sqlite3.connect('file:'+sys.argv[1].replace(chr(92),'/')+'?mode=ro',uri=True);print('|'.join(str(r) for r in c.execute(sys.argv[2]).fetchall()))" $Ddb $sql }
function DbWrite([string]$sql) { python -I -c "import sqlite3,sys;c=sqlite3.connect(sys.argv[1]);c.execute(sys.argv[2]);c.commit()" $Ddb $sql }
function FileName() { (FieldAfterLabel $w 'File' 'TextBox').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Val([string]$file, [string]$col) { Db "select $col from DataTable where File='$file'" }
function UndoMenu() {
    ClickEl (ById $w 'MenuItemEdit'); Start-Sleep -Milliseconds 700
    $u = PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.AutomationId -eq 'MenuItemUndo' } | Select -First 1
    $r = PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.AutomationId -eq 'MenuItemRedo' } | Select -First 1
    $text = "Undo='$($u.Current.Name)' enabled=$($u.Current.IsEnabled); Redo='$($r.Current.Name)' enabled=$($r.Current.IsEnabled)"
    Send '{ESC}'; Start-Sleep -Milliseconds 300; Send '{ESC}'; Start-Sleep -Milliseconds 300
    return $text }
# Counts elements showing the notice in any of the process's top-level windows (the notice is a popup)
function Toast() {
    $nameCond = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, 'Operation is not undoable')
    $pidCond = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)
    @($AE::RootElement.FindAll($TS::Children, $pidCond) | % { $_.FindAll($TS::Descendants, $nameCond) }).Count }
function Status() { ((All (ById $w 'StatusBar') | % { $_.Current.Name } | Select -Last 1)) }
function Focus-Image() { ClickEl (ById $w 'Thumb'); Start-Sleep -Milliseconds 300 }
function PickSpecies($k) { $combo = FieldAfterLabel $w 'Species' 'ComboBox'; ClickEl $combo; Start-Sleep -Milliseconds 600; $items = @(PopupItems $procId 'ControlType.ListItem' | ? { $_.Current.Name -and $_.Current.Name -notmatch 'ComboBoxItem' }); ClickEl $items[$k]; Start-Sleep -Milliseconds 900 }
function TypeNote([string]$text) { $tb = FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $tb; Start-Sleep -Milliseconds 300; Send '{END}'; foreach ($ch in $text.ToCharArray()) { Send "$ch"; Start-Sleep -Milliseconds 120 }; Start-Sleep -Milliseconds 600 }
function Check([bool]$ok, [string]$what) { if ($ok) { "PASS  $what" } else { "FAIL  $what" } }

$w = $null; for ($i = 0; $i -lt 40; $i++) { $w = MainWin $procId; if ($w -and (FieldAfterLabel $w 'Note0' 'TextBox')) { break }; Start-Sleep 1 }
Start-Sleep 2; Front $w

# 0. Empty history: Ctrl+Z shows the notice; menu items are greyed out
ClickEl (ById $w 'FirstFile'); Start-Sleep 1; Focus-Image
"menu at start: $(UndoMenu)"
Send '^z'; Start-Sleep -Milliseconds 500
Check ((Toast) -gt 0) "0 empty history: Ctrl+Z shows 'Operation is not undoable'"
Start-Sleep 3

# 1. Undo and redo of a typed note and a choice
$f1 = FileName; $note0 = Val $f1 'Note0'; $sp0 = Val $f1 'Species'
TypeNote 'ZZ'; PickSpecies $(if ($sp0 -eq "('Bear',)") { 2 } else { 1 }); Start-Sleep 1
$note1 = Val $f1 'Note0'; $sp1 = Val $f1 'Species'
"file $f1 note '$note0' -> '$note1', species '$sp0' -> '$sp1'"
"menu after edits: $(UndoMenu)"
Focus-Image; Send '^z'; Start-Sleep 2
Check ((Val $f1 'Species') -eq $sp0 -and (Val $f1 'Note0') -eq $note1) "1a Ctrl+Z undid the Species choice only"
Send '^z'; Start-Sleep 2
Check ((Val $f1 'Note0') -eq $note0) "1b Ctrl+Z undid the typed note as one step ('$(Val $f1 'Note0')')"
$uiNote = (FieldAfterLabel $w 'Note0' 'TextBox').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
Check ("('$uiNote',)" -eq $note0) "1c the Note0 field on screen shows the undone value ('$uiNote')"
"status: $(Status)"
Send '^y'; Start-Sleep 2
Check ((Val $f1 'Note0') -eq $note1) "1d Ctrl+Y redid the note"
Send '^+z'; Start-Sleep 2
Check ((Val $f1 'Species') -eq $sp1) "1e Ctrl+Shift+Z redid the Species choice"
"menu after redo: $(UndoMenu)"

# 2. Undo goes back to the changed file
ClickEl (ById $w 'StepForward'); Start-Sleep 1; ClickEl (ById $w 'StepForward'); Start-Sleep 1
$f3 = FileName; $n3 = Val $f3 'Note0'
TypeNote 'NAV'
for ($i = 0; $i -lt 5; $i++) { ClickEl (ById $w 'StepForward'); Start-Sleep -Milliseconds 700 }
$fAway = FileName
Focus-Image; Send '^z'; Start-Sleep 2
Check ((FileName) -eq $f3 -and (Val $f3 'Note0') -eq $n3) "2 undo from $fAway went back to $f3 and restored its note"

# 3. Undo of Copy to all restores each file's own value
$before = Db "select Id,Note0 from DataTable order by Id"
SetText $w 'Note0' 'ALL'; ContextAction $procId $w 'Note0' 'Copy to all' | Out-Null; Start-Sleep 3
$allSame = (Db "select count(distinct Note0) from DataTable") -eq '(1,)'
Focus-Image; Send '^z'; Start-Sleep 3
# The SetText typing before Copy to all is its own step, so undo it too to return to the starting values
Send '^z'; Start-Sleep 2
$after = Db "select Id,Note0 from DataTable order by Id"
Check ($allSame -and $after -eq $before) "3 Copy to all made all notes the same, and undo restored every file's own note"

# 4. A change made another way makes undo refuse, changing nothing
$f4 = FileName
TypeNote 'MM'; Start-Sleep 1
DbWrite "update DataTable set Note0='CHANGED ELSEWHERE' where File='$f4'"
Focus-Image; Send '^z'; Start-Sleep 2
Check ((Val $f4 'Note0') -eq "('CHANGED ELSEWHERE',)") "4a undo refused, leaving the other change in place"
Check ((Toast) -gt 0) "4b the 'Operation is not undoable' notice was shown"
"status: $(Status)"
"menu after refusal: $(UndoMenu)"

# 5. Ctrl+Z while typing in a data entry field is Timelapse's undo, removing the whole typed value
Start-Sleep 3
ClickEl (ById $w 'StepForward'); Start-Sleep 1
$f5 = FileName; $n5 = Val $f5 'Note0'
TypeNote 'QRS'
Send '^z'; Start-Sleep 2
$ui5 = (FieldAfterLabel $w 'Note0' 'TextBox').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
Check ((Val $f5 'Note0') -eq $n5 -and "('$ui5',)" -eq $n5) "5 Ctrl+Z with focus in Note0 undid the typed 'QRS' (database and screen)"

# 6. Date/time picker edit: undo restores the DateTime
$f6 = FileName; $d6 = Val $f6 'DateTime'
$dt = FieldAfterLabel $w 'DateTime' 'TextBox'; ClickEl $dt; Start-Sleep -Milliseconds 400; Send '{HOME}'; Send '{UP}'; Start-Sleep -Milliseconds 800; Send '{UP}'; Start-Sleep 1
$d6b = Val $f6 'DateTime'
Focus-Image; Send '^z'; Start-Sleep 2
Check ($d6b -ne $d6 -and (Val $f6 'DateTime') -eq $d6) "6 DateTime $d6 -> $d6b, undo restored it"
"menu at end: $(UndoMenu)"
