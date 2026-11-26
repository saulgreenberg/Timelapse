# B4/B6 check (Phase 1.5): import a CSV with undo on, then undo and redo it, checking the database each time.
#   1. fingerprint the CSV's fields in the database before the import
#   2. import the CSV (timed), and check the database now matches the CSV
#   3. Ctrl+Z: the database matches the fingerprint from before the import
#   4. Ctrl+Y: the database matches the CSV again
# $csvArgs: "<csv path>|<ddb path>"
param([int]$procId,[string]$csvArgs)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$csv, $ddb = $csvArgs.Split('|')
function Fingerprint([string]$what){ python -I "$PSScriptRoot\fingerprint.py" $ddb $csv $what }
$w = WaitLoaded $procId
$beforeImport = Fingerprint 'db'
"before import: $beforeImport"
CsvImport $procId $w $csv
"after import:  $(Fingerprint 'db')   (CSV: $(Fingerprint 'csv'))"
foreach($key in @('^z','^y')){
  Front $w; $n = TimingLines; $sw = [Diagnostics.Stopwatch]::StartNew()
  Send $key
  $l = WaitTiming 'Select and show files' $n 300; $sw.Stop()
  $fp = Fingerprint 'db'
  $expected = if($key -eq '^z'){ $beforeImport } else { Fingerprint 'csv' }
  "{0}: {1:N1} s (reselect {2} ms); database {3}" -f $(if($key -eq '^z'){'undo'}else{'redo'}), $sw.Elapsed.TotalSeconds, $(if($l){[math]::Round([double]$l.Milliseconds)}else{'?'}), $(if($fp -eq $expected){'MATCHES'}else{"DIFFERS ($fp vs $expected)"})
}
