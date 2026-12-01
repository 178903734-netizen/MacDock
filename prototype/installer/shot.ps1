# 全屏截图（DPI 感知），可裁切+缩放后再存，PNG 体积压到 8MB 以下方便直接看
# 用法：shot.ps1 -Path "a.png" [-Scale 0.5] [-Crop "x,y,w,h"]
param(
    [Parameter(Mandatory=$true)][string]$Path,
    [double]$Scale = 0.5,
    [string]$Crop = ""
)
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace D -Name P -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern int GetSystemMetrics(int idx);
"@
[void][D.P]::SetProcessDPIAware()
Start-Sleep -Milliseconds 120

$sw = [D.P]::GetSystemMetrics(78)
$sh = [D.P]::GetSystemMetrics(79)
$shot = New-Object System.Drawing.Bitmap -ArgumentList $sw, $sh
$g1 = [System.Drawing.Graphics]::FromImage($shot)
$g1.CopyFromScreen(0, 0, 0, 0, $shot.Size)

$rect = New-Object System.Drawing.Rectangle -ArgumentList 0, 0, $sw, $sh
if ($Crop -ne "") {
    $p = $Crop.Split(',')
    $rect = New-Object System.Drawing.Rectangle -ArgumentList ([int]$p[0]), ([int]$p[1]), ([int]$p[2]), ([int]$p[3])
}

$dw = [int]($rect.Width * $Scale)
$dh = [int]($rect.Height * $Scale)
$canvas = New-Object System.Drawing.Bitmap -ArgumentList $dw, $dh
$g2 = [System.Drawing.Graphics]::FromImage($canvas)
$g2.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$dest = New-Object System.Drawing.Rectangle -ArgumentList 0, 0, $dw, $dh
$g2.DrawImage($shot, $dest, $rect, [System.Drawing.GraphicsUnit]::Pixel)

$dir = Split-Path -Parent $Path
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
$canvas.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
$g1.Dispose(); $g2.Dispose(); $shot.Dispose(); $canvas.Dispose()
Write-Output ("saved " + $Path + " " + $dw + "x" + $dh)
