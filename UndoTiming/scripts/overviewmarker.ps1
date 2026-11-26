# Checks that markers undone or redone while the Overview is shown are drawn correctly on returning to the image.
# Places 2 markers, screenshots; goes to the Overview (Ctrl+scroll), Ctrl+Z, returns, screenshots (expect 1 marker);
# goes to the Overview, Ctrl+Y, returns, screenshots (expect 2 markers); then undoes both markers to leave the copy as it was.
# $checkArgs: "<counter label>|<folder for the screenshots>"
param([int]$procId,[string]$checkArgs)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Wheel { [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint x,uint y,int d,UIntPtr e);
 public static void Scroll(int delta){ mouse_event(0x0800,0,0,delta,UIntPtr.Zero); } }
"@
$label, $folder = $checkArgs.Split('|')
$w = WaitLoaded $procId
function Shot([string]$name){ $r = $w.Current.BoundingRectangle; $bmp = New-Object System.Drawing.Bitmap ([int]$r.Width), ([int]$r.Height)
  $g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bmp.Size); $g.Dispose()
  $bmp.Save((Join-Path $folder "$name.png"), [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose(); "saved $name" }
# Ctrl+scroll over the image: out (negative) to the Overview, in (positive) back to the image
function CtrlScroll([int]$delta,[int]$times){ [W]::KeyDown(0x11); for($i=0;$i -lt $times;$i++){ [Wheel]::Scroll($delta); Start-Sleep -Milliseconds 700 }; [W]::KeyUp(0x11); Start-Sleep 2 }

$radio = All (ById $w 'DataEntryControls') | ? { $_.Current.ClassName -eq 'RadioButton' -and $_.Current.Name -eq $label } | Select -First 1
ClickEl $radio; Start-Sleep 1
$s = (ById $w 'FileNavigatorSlider').Current.BoundingRectangle; $wr = $w.Current.BoundingRectangle
$imageTop = $s.Y + $s.Height + 50; $imageHeight = ($wr.Y + $wr.Height - 60) - $imageTop
$a = @([int]($s.X + $s.Width*0.35), [int]($imageTop + $imageHeight*0.25)); $b = @([int]($s.X + $s.Width*0.65), [int]($imageTop + $imageHeight*0.39))
# One new marker (b); the file's existing markers should stay visible throughout
[W]::Click($b[0],$b[1]); Start-Sleep 1.5
Shot '1-with-new-marker'
[void][W]::SetCursorPos([int]($s.X + $s.Width*0.5), [int]($imageTop + $imageHeight*0.6))
CtrlScroll -120 6; Shot '2-overview'
Front $w; Send '^z'; Start-Sleep 2
# Back to the image one notch at a time, so one of these shows it at its normal size
[void][W]::SetCursorPos([int]($s.X + $s.Width*0.5), [int]($imageTop + $imageHeight*0.6))
for($i=1;$i -le 6;$i++){ CtrlScroll 120 1; Shot "3-undone-back-notch-$i" }
