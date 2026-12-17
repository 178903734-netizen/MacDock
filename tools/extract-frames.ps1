$ErrorActionPreference = 'Stop'

$ff  = 'C:\Users\23764\AppData\Local\Programs\Python\Python312\Lib\site-packages\imageio_ffmpeg\binaries\ffmpeg-win-x86_64-v7.1.exe'
$src = 'D:\MacDock\jepa-video-assets'
$out = Join-Path $src 'frames'
if (-not (Test-Path $out)) { New-Item -ItemType Directory -Path $out -Force | Out-Null }

$jobs = @(
    @{ file = 'x-video-2-18s.mp4'; tag = 'v2'; times = @(1.5, 4.5, 9.5, 11.5, 14.5, 16.8) },
    @{ file = 'x-video-1-11s.mp4'; tag = 'v1'; times = @(0.5, 3.0, 4.5, 6.5, 9.5, 10.8) }
)

foreach ($j in $jobs) {
    $in = Join-Path $src $j.file
    foreach ($t in $j.times) {
        $name = '{0}-{1:00.0}s.jpg' -f $j.tag, $t
        $dst  = Join-Path $out $name
        & $ff -y -hide_banner -loglevel error -i $in -ss $t -frames:v 1 -q:v 2 $dst
        if ($LASTEXITCODE -ne 0) { throw "extract failed: $name" }
        Write-Output "wrote $name"
    }
}

# 带时间码的联系表
$font = 'C\:/Windows/Fonts/msyh.ttc'
foreach ($j in $jobs) {
    $in  = Join-Path $src $j.file
    $dst = Join-Path $out ('{0}-contact.jpg' -f $j.tag)
    $vf  = "fps=1,scale=480:-1,drawtext=fontfile='$font':text='%{pts\:hms}':x=10:y=10:fontsize=28:fontcolor=white:box=1:boxcolor=black@0.7,tile=3x6"
    & $ff -y -hide_banner -loglevel error -i $in -vf $vf -frames:v 1 -q:v 3 $dst
    if ($LASTEXITCODE -ne 0) { Write-Output "contact sheet failed for $($j.tag)" } else { Write-Output "wrote $($j.tag)-contact.jpg" }
}

Get-ChildItem $out | Select-Object Name, Length | Format-Table -AutoSize | Out-String
