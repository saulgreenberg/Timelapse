param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId; Front $w
$dt=FieldAfterLabel $w 'DateTime' 'TextBox'; ClickEl $dt; Start-Sleep -Milliseconds 400
Send '{HOME}'; Start-Sleep -Milliseconds 200
for($i=0;$i -lt 20;$i++){ if($i -lt 10){Send '{UP}'}else{Send '{DOWN}'}; Start-Sleep -Milliseconds 500 }
Start-Sleep 1
$thumb=$w.FindFirst($TS::Descendants,(New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty,'Thumb')))
ClickEl $thumb; Start-Sleep -Milliseconds 500
for($i=0;$i -lt 200;$i++){ Send '{RIGHT}'; Start-Sleep -Milliseconds 120 }
Start-Sleep 2
