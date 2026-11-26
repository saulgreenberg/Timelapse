# Imports each of the given CSV files in turn (File > Export/Import > Import from .csv), answering the dialogs on the way,
# and reports the database write time logged by Timelapse and the overall time seen here.
# $files: CSV paths separated by ';'
param([int]$procId,[string]$files)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$w = WaitLoaded $procId
foreach($csv in $files.Split(';')){
  $before = TimingLines
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $err = MenuPath $procId $w @('name:File','MenuItemExportData','MenuItemImportFromCsv'); if($err){ "$csv : $err"; continue }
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
    if($chosen){ "$([IO.Path]::GetFileName($csv)) result dialog: '$($d.Current.Name)'"; $done = $true }
    if($ok){ Front $d; ClickEl $ok } else { "no OK button in '$($d.Current.Name)'"; Describe $d; $done = $true }
    Start-Sleep 1
  }
  $sw.Stop()
  $write = Import-Csv "$env:TEMP\TimelapseUndoTiming.csv" | Select-Object -Skip $before | ? Operation -like 'Bulk update*'
  "{0}: overall {1:N1} s; {2}" -f [IO.Path]::GetFileName($csv), $sw.Elapsed.TotalSeconds, (($write | % { "$($_.Operation) $([math]::Round([double]$_.Milliseconds)) ms ($($_.Files) updates)" }) -join '; ')
  Start-Sleep 3
}
