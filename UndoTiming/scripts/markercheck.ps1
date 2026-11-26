# P2.2 check: marker undo and redo, on a copy with real images and a counter (default: the Rundelview copy's Counter0).
# Selects the counter, clicks 3 points on the image, then undoes 3 times and redoes 3 times; then removes a marker with a
# right-click and undoes that. After each action it reports the database: the file's counter, marker count, and whether it has a Markers row.
# $checkArgs: "<ddb path>|<counter label>"
param([int]$procId,[string]$checkArgs)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$ddb, $label = $checkArgs.Split('|')
$script:fileId = ''
function Db([string]$what){ $r = python -I "$PSScriptRoot\markerdb.py" $ddb $label $script:fileId; "{0,-22} {1}" -f $what, $r }
$w = WaitLoaded $procId
Db 'before'

# Select the counter (its label is a radio button)
$radio = All (ById $w 'DataEntryControls') | ? { $_.Current.ClassName -eq 'RadioButton' -and $_.Current.Name -eq $label } | Select -First 1
if(-not $radio){ "no counter radio button '$label'"; return }
ClickEl $radio; Start-Sleep 1

# Three points on the image, away from its edges. The image canvas isn't visible to UI Automation, so its area is taken
# from the layout: the file navigation slider is above it (same width, with the tabs in between), and it fills the window below
$slider = ById $w 'FileNavigatorSlider'; if(-not $slider){ "no FileNavigatorSlider"; return }
$s = $slider.Current.BoundingRectangle; $wr = $w.Current.BoundingRectangle
$imageTop = $s.Y + $s.Height + 50; $imageHeight = ($wr.Y + $wr.Height - 60) - $imageTop
$points = @(@(0.35,0.25), @(0.5,0.32), @(0.65,0.39)) | % { ,@([int]($s.X + $s.Width*$_[0]), [int]($imageTop + $imageHeight*$_[1])) }
"points: $(($points | % { "($($_[0]),$($_[1]))" }) -join ' ')"  
foreach($p in $points){ [W]::Click($p[0],$p[1]); Start-Sleep -Milliseconds 1500 }
$first = python -I "$PSScriptRoot\markerdb.py" $ddb $label
if($first -match 'id=(\d+)'){ $script:fileId = $Matches[1] }
Db 'after 3 markers'

foreach($i in 1..3){ Front $w; Send '^z'; Start-Sleep 2; Db "undo $i" }
foreach($i in 1..3){ Front $w; Send '^y'; Start-Sleep 2; Db "redo $i" }

# Remove the last marker with a right-click on it, then undo the removal
$p = $points[2]; [W]::RClick($p[0],$p[1]); Start-Sleep 2; Db 'right-click removal'
Front $w; Send '^z'; Start-Sleep 2; Db 'undo removal'
# Leave the copy as it was: undo the three markers
foreach($i in 1..3){ Front $w; Send '^z'; Start-Sleep 2 }
Db 'cleaned up'
