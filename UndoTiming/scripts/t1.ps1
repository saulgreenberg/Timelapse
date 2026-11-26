param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
$note=FieldAfterLabel $w 'Note0' 'TextBox'; ClickEl $note; Start-Sleep -Milliseconds 300
Send '^a'; Send '{DEL}'; Start-Sleep -Milliseconds 300
foreach($ch in 'abcdefghijklmnopqrst'.ToCharArray()){ Send "$ch"; Start-Sleep -Milliseconds 150 }
Start-Sleep 1
$combo=FieldAfterLabel $w 'Species' 'ComboBox'; ClickEl $combo; Start-Sleep -Milliseconds 600
Send '{ESC}'; Start-Sleep -Milliseconds 300
$items=$combo.FindAll($TS::Descendants,$C::TrueCondition) | % { $_.Current.Name } | ? { $_ }
"combo items: $($items -join '|')"
for($i=0;$i -lt 20;$i++){ if(($i % 8) -lt 4){ Send '{DOWN}' } else { Send '{UP}' }; Start-Sleep -Milliseconds 400 }
Start-Sleep 1
$flag=FieldAfterLabel $w 'Flag0' 'CheckBox'
for($i=0;$i -lt 20;$i++){ ClickEl $flag; Start-Sleep -Milliseconds 400 }
Start-Sleep 2
"note now: $((FieldAfterLabel $w 'Note0' 'TextBox').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value)"
