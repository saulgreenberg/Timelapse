# P2.5 check: Delete data of the current file (Edit > Delete > Only the data associated with the current file), then undo, redo and undo,
# comparing the file's complete record (data row, markers, detections, video rows) with its fingerprint before the deletion.
# $checkArgs: "<ddb path>|<file id shown first>"
param([int]$procId,[string]$checkArgs)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$ddb, $fileId = $checkArgs.Split('|')
function Record(){ python -I "$PSScriptRoot\filerecord.py" $ddb $fileId }
$w = WaitLoaded $procId
$before = Record
"before:        $before"

$err = MenuPath $procId $w @('MenuItemEdit','MenuItemDelete','MenuItemDeleteCurrentData'); if($err){ $err; return }
$d = WaitDialog $procId $w; if(-not $d){ "no Delete dialog"; return }
$confirm = ById $d 'chkboxConfirm'; if($confirm -and $confirm.Current.IsEnabled){ $confirm.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle(); Start-Sleep -Milliseconds 500 }
$start = ButtonIn $d 'StartDoneButton'; ClickEl $start
for($k=0;$k -lt 60;$k++){ Start-Sleep 1; $d = Dialogs $procId $w | Select -First 1; if(-not $d){ break }; $done = ButtonIn $d 'StartDoneButton'; if($done -and $done.Current.Name -match 'Done|Close|Okay'){ ClickEl $done; Start-Sleep 2; break } }
Start-Sleep 3
"after delete:  $(Record)"

foreach($key in @('^z','^y','^z')){
  Front $w; $n = TimingLines; Send $key
  [void](WaitTiming 'Select and show files' $n 60); Start-Sleep 2
  $now = Record
  $label = if($key -eq '^z'){'undo'}else{'redo'}
  "{0,-14} {1}{2}" -f "${label}:", $now, $(if($key -eq '^z'){ if($now -eq $before){'  MATCHES before'}else{'  DIFFERS from before'} }else{''})
}
