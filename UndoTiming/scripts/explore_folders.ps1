# Lists what UI Automation sees of the Folder data tab: the main tabs, the level tabs, and the controls of the selected level's panel.
# $fileNumber: the (1-based) file to show first, via the navigation slider
param([int]$procId,[string]$fileNumber)
. "$PSScriptRoot\common.ps1"; . "$PSScriptRoot\bulk.ps1"
$w = WaitLoaded $procId
$slider = ById $w 'FileNavigatorSlider'
$slider.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).SetValue([double]$fileNumber); Start-Sleep 2
All $w | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.TabItem' } | % { "TAB name='{0}' id={1} selected={2}" -f $_.Current.Name, $_.Current.AutomationId, $_.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected }
# The main tabs (AvalonDock documents) have no readable names; they are, in order: Instructions, View images, Data table, Folder data
$folderTab = @(All $w | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.TabItem' -and $_.Current.Name -eq 'AvalonDock.Layout.LayoutDocument' })[3]
if($folderTab){ $folderTab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep 2 }
"--- after selecting Folder data"
All $w | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.TabItem' } | % { "TAB name='{0}' id={1} selected={2}" -f $_.Current.Name, $_.Current.AutomationId, $_.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected }
$meta = ById $w 'MetadataUI'
"MetadataUI found: $([bool]$meta)"
if($meta){ All $meta | ? { -not $_.Current.IsOffscreen -and $_.Current.ControlType.ProgrammaticName -in 'ControlType.Text','ControlType.Edit','ControlType.Button','ControlType.ComboBox' -and ($_.Current.Name -or $_.Current.ControlType.ProgrammaticName -ne 'ControlType.Text') } | Select -First 40 |
  % { "  {0} id={1} name='{2}' class={3}" -f $_.Current.ControlType.ProgrammaticName.Replace('ControlType.',''), $_.Current.AutomationId, ($_.Current.Name -replace '\s+',' '), $_.Current.ClassName } }
# A screenshot of the window, to see the Folder data layout
Add-Type -AssemblyName System.Drawing
$r = $w.Current.BoundingRectangle; "window: $r"
$bmp = New-Object System.Drawing.Bitmap ([int]$r.Width), ([int]$r.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen([int]$r.X, [int]$r.Y, 0, 0, $bmp.Size); $g.Dispose()
$bmp.Save("$env:TEMP\folders.png", [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose(); "saved"
