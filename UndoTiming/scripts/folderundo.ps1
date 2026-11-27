# Saul's sequence on the practice copy: on a Station2 image, edit a Deployment (level 3) field, create Station2's data (level 2) with
# 'Click to edit data for this folder', edit a Station field, then Ctrl+Z three times. After each undo, report which level tab is selected
# and the database's folder data.
# $checkArgs: "<1-based file number of a Station2 image>|<ddb path>"
param([int]$procId,[string]$checkArgs)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$fileNumber, $ddb, $mode = $checkArgs.Split('|')  # $mode "notab": leave the Station Name typed but uncommitted (cursor still in it) before undoing
$SIP = [System.Windows.Automation.SelectionItemPattern]::Pattern
function Db(){ python -I "$PSScriptRoot\folderdb.py" $ddb }
function LevelTabs($meta){ @(All $meta | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.TabItem' }) }
function SelectedLevel($meta){ (LevelTabs $meta | ? { $_.GetCurrentPattern($SIP).Current.IsSelected } | % { $_.Current.Name }) -join ',' }
function SelectLevel($meta,[string]$name){ $t = LevelTabs $meta | ? { $_.Current.Name -match $name } | Select -First 1; $t.GetCurrentPattern($SIP).Select(); Start-Sleep 1 }
# The text box following a field's label, in the selected level's panel
function FieldBox($meta,[string]$label){
  $found = $false
  foreach($e in (All $meta | ? { -not $_.Current.IsOffscreen })){
    if(-not $found -and $_.Current -eq $null){}
    if(-not $found -and $e.Current.AutomationId -eq 'ControlLabel' -and $e.Current.Name -eq $label){ $found = $true; continue }
    if($found -and $e.Current.ControlType.ProgrammaticName -eq 'ControlType.Edit'){ return $e } } }
function TypeInto($box,[string]$text,[bool]$commit=$true){ ClickEl $box; Start-Sleep -Milliseconds 400; Send '^a'; Send $text; Start-Sleep -Milliseconds 300; if($commit){ Send '{TAB}' }; Start-Sleep 1 }

$w = WaitLoaded $procId
(ById $w 'FileNavigatorSlider').GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).SetValue([double]$fileNumber); Start-Sleep 2
# The main tabs are, in order: Instructions, View images, Data table, Folder data
@(All $w | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.TabItem' -and $_.Current.Name -eq 'AvalonDock.Layout.LayoutDocument' })[3].GetCurrentPattern($SIP).Select(); Start-Sleep 2
$meta = ById $w 'MetadataUI'
"level tabs: $((LevelTabs $meta | % { $_.Current.Name }) -join ' | ')"
"start:            $(Db)"

SelectLevel $meta 'Deployment'
$box = FieldBox $meta 'Deployment Name'; if(-not $box){ "no Deployment Name box"; return }
TypeInto $box 'UndoTestA'
"edited level 3:   $(Db)   [tab: $(SelectedLevel $meta)]"

SelectLevel $meta 'Station'
$add = ById $meta 'ButtonAddMetadata'; if(-not $add){ "no ButtonAddMetadata"; return }
ClickEl $add; Start-Sleep 2
"created level 2:  $(Db)   [tab: $(SelectedLevel $meta)]"
$box = FieldBox $meta 'Station Name'; if(-not $box){ "no Station Name box"; return }
TypeInto $box 'UndoTestB' ($mode -ne 'notab')
"edited level 2:   $(Db)   [tab: $(SelectedLevel $meta)]   focus in folder data: $($meta.Current.HasKeyboardFocus -or ((All $meta | ? { $_.Current.HasKeyboardFocus }) -ne $null))"

foreach($i in 1..3){
  Send '^z'; Start-Sleep 2
  "undo $i (Ctrl+Z):  $(Db)   [tab: $(SelectedLevel $meta)]   status: $((All $w | ? { $_.Current.ClassName -eq 'TextBlock' -and $_.Current.Name -match '^(Undid|Redid|Could not|Nothing)' } | % { $_.Current.Name }) -join ' / ')   focused: $([System.Windows.Automation.AutomationElement]::FocusedElement.Current.ClassName) '$([System.Windows.Automation.AutomationElement]::FocusedElement.Current.Name)'"
}
# Leave the copy as it was
foreach($i in 1..3){ Send '^y'; Start-Sleep 1 }
foreach($i in 1..3){ [void](MenuPath $procId $w @('MenuItemEdit','MenuItemUndo')); Start-Sleep 2 }
"after redo and menu undo x3: $(Db)   [tab: $(SelectedLevel $meta)]"
