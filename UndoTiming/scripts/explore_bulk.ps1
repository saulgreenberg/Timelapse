# Opens each bulk dialog in turn, describes its controls, and cancels it (for writing the timing scripts)
param([int]$procId)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$w = WaitLoaded $procId
$fields = All (ById $w 'DataEntryControls') | ? { $_.Current.ClassName -eq 'Text' } | % { $_.Current.Name }
"FIELD LABELS: $($fields -join ' | ')"
foreach($path in @(@('MenuItemEdit','MenuItemPopulateFieldWithGUID'), @('MenuItemEdit','MenuItemPopulateEpisodeField'),
                   @('MenuItemEdit','MenuItemDateCorrection','MenuItemDateTimeFixedCorrection'))){
  $err = MenuPath $procId $w $path; if($err){ "$($path -join '>'): $err"; continue }
  $d = WaitDialog $procId $w; if(-not $d){ "$($path -join '>'): no dialog"; continue }
  Describe $d
  $cancel = ButtonIn $d 'CancelButton'; if($cancel){ ClickEl $cancel } else { Send '{ESC}' }; Start-Sleep 2
  $d2 = Dialogs $procId $w | Select -First 1; if($d2){ "still open: $($d2.Current.Name)"; Describe $d2; Send '{ESC}'; Start-Sleep 1 }
}
