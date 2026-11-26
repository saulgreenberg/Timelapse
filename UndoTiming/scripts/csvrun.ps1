# Imports each of the given CSV files in turn (File > Export/Import > Import from .csv), answering the dialogs on the way,
# and reports the database write time logged by Timelapse and the overall time seen here.
# $files: CSV paths separated by ';'
param([int]$procId,[string]$files)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$w = WaitLoaded $procId
foreach($csv in $files.Split(';')){ CsvImport $procId $w $csv; Start-Sleep 3 }
