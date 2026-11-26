# Saves a screenshot of the main window to the given path, and lists the bounding boxes of a few landmark elements
param([int]$procId,[string]$path)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
Add-Type -AssemblyName System.Drawing
$w = WaitLoaded $procId
$r = $w.Current.BoundingRectangle
"window: $r"
foreach($id in 'FileNavigatorSlider','DataEntryControls','CopyPreviousValuesButton'){ $e = ById $w $id; if($e){ "${id}: $($e.Current.BoundingRectangle)" } }
$bmp = New-Object System.Drawing.Bitmap ([int]$r.Width), ([int]$r.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bmp.Size); $g.Dispose()
$bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
"saved $path"
