Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W {
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
 [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint x,uint y,uint d,UIntPtr e);
 [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte sc, uint f, UIntPtr e);
 public static void Click(int x,int y){SetCursorPos(x,y);mouse_event(2,0,0,0,UIntPtr.Zero);mouse_event(4,0,0,0,UIntPtr.Zero);}
 public static void RClick(int x,int y){SetCursorPos(x,y);mouse_event(8,0,0,0,UIntPtr.Zero);mouse_event(16,0,0,0,UIntPtr.Zero);}
 public static void Key(byte vk){keybd_event(vk,0,0,UIntPtr.Zero);keybd_event(vk,0,2,UIntPtr.Zero);}
 public static void KeyDown(byte vk){keybd_event(vk,0,0,UIntPtr.Zero);}
 public static void KeyUp(byte vk){keybd_event(vk,0,2,UIntPtr.Zero);}
}
"@
$AE=[System.Windows.Automation.AutomationElement]; $TS=[System.Windows.Automation.TreeScope]; $C=[System.Windows.Automation.Condition]
function MainWin([int]$procId){ $AE::RootElement.FindFirst($TS::Children,(New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty,$procId))) }
function Center($el){ $r=$el.Current.BoundingRectangle; [int]($r.X+$r.Width/2),[int]($r.Y+$r.Height/2) }
function ClickEl($el){ $x,$y=Center $el; [W]::Click($x,$y) }

Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Dpi { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }
"@
[void][Dpi]::SetProcessDPIAware()
$walker=[System.Windows.Automation.TreeWalker]::ControlViewWalker
function All($root){ $root.FindAll($TS::Descendants,$C::TrueCondition) }
function Front($w){ [void][W]::SetForegroundWindow([IntPtr]$w.Current.NativeWindowHandle); Start-Sleep -Milliseconds 300 }
# The input element that follows the label with the given text in the data entry panel
function FieldAfterLabel($w,[string]$label,[string]$class){
  $els=All ($w.FindFirst($TS::Descendants,(New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty,'DataEntryControls'))))
  $found=$false
  foreach($e in $els){ if(-not $found -and $e.Current.ClassName -in 'Text','RadioButton' -and $e.Current.Name -eq $label){$found=$true; continue}
    if($found -and $e.Current.ClassName -eq $class){ return $e } }
}
function Csv(){ Get-Content "$env:TEMP\TimelapseUndoTiming.csv" }
function Send([string]$keys){ [System.Windows.Forms.SendKeys]::SendWait($keys) }
# List items currently visible in any popup of the process (an open combo box drop-down or context menu)
function PopupItems([int]$procId,[string]$type){
  $cond=New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty,$procId)
  $AE::RootElement.FindAll($TS::Children,$cond) | % { $_.FindAll($TS::Descendants,$C::TrueCondition) } | ? { $_.Current.ControlType.ProgrammaticName -eq $type -and -not $_.Current.IsOffscreen -and $_.Current.BoundingRectangle.Width -gt 0 }
}
function ById($root,[string]$id){ $root.FindFirst($TS::Descendants,(New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty,$id))) }
function MenuClick([int]$procId,$w,[string]$topId,[string]$itemId){
  ClickEl (ById $w $topId); Start-Sleep -Milliseconds 600
  $it = PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.AutomationId -eq $itemId } | Select -First 1
  if(-not $it){ Send '{ESC}'; return $false }; ClickEl $it; return $true }
function SetText($w,[string]$label,[string]$value){ $tb=FieldAfterLabel $w $label 'TextBox'; ClickEl $tb; Start-Sleep -Milliseconds 300; Send '^a'; Start-Sleep -Milliseconds 100; Send $value; Start-Sleep -Milliseconds 600 }
function Dialogs([int]$procId,$w){
  $cond=New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty,$procId)
  @($AE::RootElement.FindAll($TS::Children,$cond) | ? { $_.Current.AutomationId -ne 'Timelapse' }) + @($w.FindAll($TS::Children,$C::TrueCondition) | ? { $_.Current.ControlType.ProgrammaticName -eq 'ControlType.Window' -and $_.Current.Name -ne 'Quick Paste' }) }
function ContextAction([int]$procId,$w,[string]$label,[string]$item){
  $lab = All (ById $w 'DataEntryControls') | ? { $_.Current.ClassName -eq 'Text' -and $_.Current.Name -eq $label } | Select -First 1
  $x,$y=Center $lab; [W]::RClick($x,$y); Start-Sleep -Milliseconds 800
  $mi = PopupItems $procId 'ControlType.MenuItem' | ? { $_.Current.Name -eq $item } | Select -First 1
  if(-not $mi){ Send '{ESC}'; return "no menu item '$item'" }
  ClickEl $mi; Start-Sleep -Milliseconds 1200
  $d = Dialogs $procId $w | Select -First 1
  if(-not $d){ return "no dialog" }
  $btns = $d.FindAll($TS::Descendants,(New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button)))
  $names = ($btns | % { $_.Current.Name }) -join '|'
  $ok = $btns | ? { $_.Current.Name -match '^(Okay|OK|Ok|Yes|Copy)' } | Select -First 1
  if(-not $ok){ return "dialog '$($d.Current.Name)' buttons: $names (none clicked)" }
  ClickEl $ok; return "clicked '$($ok.Current.Name)' in '$($d.Current.Name)' [$names]" }
