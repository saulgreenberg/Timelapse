# Helpers for driving the bulk-operation dialogs (Phase 1.5). Dot-source after common.ps1.

# Wait until the main window has finished loading (its data entry panel has a field), then bring it to the front
function WaitLoaded([int]$procId){
  $w=$null; for($k=0;$k -lt 180;$k++){ $w=MainWin $procId; if($w -and (ById $w 'DataEntryControls') -and @(All (ById $w 'DataEntryControls') | ? { $_.Current.ClassName -eq 'TextBox' }).Count){ break }; Start-Sleep 1 }
  Start-Sleep 3; Front $w; return $w }

# Click a top-level menu, then (optionally) a submenu, then an item, all by AutomationId (the XAML Name)
#   A top-level menu without a Name is given as 'name:<header>', e.g. 'name:File'
function MenuPath([int]$procId,$w,[string[]]$ids){
  $top = if($ids[0] -like 'name:*'){ $w.FindFirst($TS::Descendants,(New-Object System.Windows.Automation.AndCondition((New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty,$ids[0].Substring(5))),(New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty,[System.Windows.Automation.ControlType]::MenuItem))))) } else { ById $w $ids[0] }
  ClickEl $top; Start-Sleep -Milliseconds 700
  for($i=1;$i -lt $ids.Count;$i++){
    $it = PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.AutomationId -eq $ids[$i] } | Select -First 1
    if(-not $it){ Send '{ESC}{ESC}{ESC}'; return "menu item $($ids[$i]) not found" }
    if(-not $it.Current.IsEnabled){ Send '{ESC}{ESC}{ESC}'; return "menu item $($ids[$i]) is disabled" }
    ClickEl $it; Start-Sleep -Milliseconds 700 }
  return $null }

# The first dialog of the process, waiting up to the given seconds for it to appear
function WaitDialog([int]$procId,$w,[int]$seconds=20){
  for($k=0;$k -lt $seconds*2;$k++){ $d = Dialogs $procId $w | Select -First 1; if($d){ return $d }; Start-Sleep -Milliseconds 500 }
  return $null }

# Describe a dialog's controls (for exploring)
function Describe($d){
  "DIALOG '$($d.Current.Name)' id=$($d.Current.AutomationId)"
  All $d | ? { $_.Current.ControlType.ProgrammaticName -in 'ControlType.Button','ControlType.ComboBox','ControlType.RadioButton','ControlType.CheckBox','ControlType.Edit','ControlType.ListItem' } |
    % { "  {0} id={1} name='{2}' enabled={3}" -f $_.Current.ControlType.ProgrammaticName.Replace('ControlType.',''),$_.Current.AutomationId,(($_.Current.Name -replace '\s+',' ')),$_.Current.IsEnabled } }

function ButtonIn($d,[string]$idOrName){
  All $d | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.Button' -and ($_.Current.AutomationId -eq $idOrName -or $_.Current.Name -eq $idOrName) } | Select -First 1 }

# Choose an item in a combo box (by its visible text), through UI Automation rather than the mouse
function ComboChoose($d,[string]$comboId,[string]$item){
  $cb = ById $d $comboId; if(-not $cb){ return "no combo $comboId" }
  $cb.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand(); Start-Sleep -Milliseconds 500
  $li = All $cb | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.ListItem' -and $_.Current.Name -eq $item } | Select -First 1
  if(-not $li){ $names = (All $cb | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.ListItem' } | % { $_.Current.Name }) -join '|'; $cb.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse(); return "no item '$item' in $comboId ($names)" }
  $li.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 300
  $cb.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse(); Start-Sleep -Milliseconds 300
  return $null }

# Import one CSV file (File > Export/Import > Import from .csv), answering the dialogs on the way, and report the times:
# overall (menu to the "imported" message) and those logged by Timelapse for the bulk update (write, and undo capture when on)
function CsvImport([int]$procId,$w,[string]$csv){
  $before = TimingLines
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $err = MenuPath $procId $w @('name:File','MenuItemExportData','MenuItemImportFromCsv'); if($err){ return "$csv : $err" }
  $chosen = $false; $done = $false
  for($k=0;$k -lt 1200 -and -not $done;$k++){
    Start-Sleep -Milliseconds 500
    $d = Dialogs $procId $w | Select -First 1
    if(-not $d){ continue }
    # The Open dialog: give it time to finish building, then Alt+N (the File name box), type the path, and Enter
    $isFileDialog = $d.Current.Name -like 'Select a .csv file*'
    if($isFileDialog -and -not $chosen){
      Start-Sleep 2; Front $d; Send '%n'; Start-Sleep -Milliseconds 400; Send '^a'; Send $csv; Start-Sleep -Milliseconds 400; Send '{ENTER}'
      $chosen = $true; Start-Sleep 2; continue }
    if($isFileDialog){ continue }
    # A Timelapse message: before choosing the file it explains CSV import; afterwards it reports the result
    $ok = All $d | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.Button' -and $_.Current.Name -match '^(Okay|OK|Ok|Yes|Import)' } | Select -First 1
    if($chosen){ $result = $d.Current.Name; $done = $true }
    if($ok){ Front $d; ClickEl $ok } else { Describe $d; $done = $true }
    Start-Sleep 1
  }
  $sw.Stop()
  $lines = Import-Csv "$env:TEMP\TimelapseUndoTiming.csv" | Select-Object -Skip $before | ? Operation -like 'Bulk update*'
  "{0} ({1}): overall {2:N1} s; {3}" -f [IO.Path]::GetFileName($csv), $result, $sw.Elapsed.TotalSeconds, (($lines | % { "$($_.Operation) $([math]::Round([double]$_.Milliseconds)) ms ($($_.Files))" }) -join '; ')
}

function TimingLines(){ if(Test-Path "$env:TEMP\TimelapseUndoTiming.csv"){ @(Import-Csv "$env:TEMP\TimelapseUndoTiming.csv").Count } else { 0 } }
# Wait for a timing line for the operation after the given line count; returns the line, or null after the timeout
function WaitTiming([string]$op,[int]$before,[int]$seconds=600){
  for($k=0;$k -lt $seconds;$k++){ Start-Sleep 1
    $l = @(Import-Csv "$env:TEMP\TimelapseUndoTiming.csv" | Select-Object -Skip $before | Where-Object Operation -eq $op) | Select -First 1
    if($l){ return $l } }
  return $null }
