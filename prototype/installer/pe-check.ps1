# 读 exe 的 PE Subsystem：2=Windows GUI（双击不弹 cmd 黑窗），3=Console
param([Parameter(Mandatory=$true)][string]$Path)
$b = [System.IO.File]::ReadAllBytes($Path)
$pe = [BitConverter]::ToInt32($b, 0x3C)
$magic = [BitConverter]::ToUInt16($b, $pe + 24)
$off = if ($magic -eq 0x20B) { $pe + 24 + 0x44 } else { $pe + 24 + 0x40 }
$sub = [BitConverter]::ToUInt16($b, $off)
$name = switch ($sub) { 2 { 'WINDOWS_GUI（无控制台窗口）' } 3 { 'CONSOLE（会弹黑窗）' } default { "未知($sub)" } }
Write-Output ("subsystem=" + $sub + " " + $name)
