param([int]$procId)
. "$PSScriptRoot\common.ps1"
$w=MainWin $procId
foreach($d in (Dialogs $procId $w)){ "DIALOG '$($d.Current.Name)'"; All $d | ? { $_.Current.ControlType.ProgrammaticName -in 'ControlType.Button','ControlType.Text','ControlType.ListItem','ControlType.RadioButton' -and $_.Current.Name } | % { "  {0}: {1}" -f $_.Current.ControlType.ProgrammaticName.Replace('ControlType.',''),($_.Current.Name -replace '\s+',' ').Substring(0,[Math]::Min(150,$_.Current.Name.Length)) } }
