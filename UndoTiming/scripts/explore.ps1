param([int]$procId,[int]$depth=12)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId
$walker=[System.Windows.Automation.TreeWalker]::ControlViewWalker
function Dump($el,$d){ if($d -gt $depth){return}; $c=$el.Current; $r=$c.BoundingRectangle
 if($c.ControlType.ProgrammaticName -notmatch 'Image$|Separator' -and -not $c.IsOffscreen){
 "{0}{1} name='{2}' id='{3}' class='{4}' rect={5},{6},{7},{8}" -f ('  '*$d),$c.ControlType.ProgrammaticName.Replace('ControlType.',''),($c.Name -replace '\s+',' ').Substring(0,[Math]::Min(60,$c.Name.Length)),$c.AutomationId,$c.ClassName,[int]$r.X,[int]$r.Y,[int]$r.Width,[int]$r.Height }
 $ch=$walker.GetFirstChild($el); while($ch){ Dump $ch ($d+1); $ch=$walker.GetNextSibling($ch) } }
Dump $w 0

