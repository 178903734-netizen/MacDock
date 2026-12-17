$ErrorActionPreference = 'Stop'

$ff  = 'C:\Users\23764\AppData\Local\Programs\Python\Python312\Lib\site-packages\imageio_ffmpeg\binaries\ffmpeg-win-x86_64-v7.1.exe'
$src = 'D:\MacDock\jepa-video-assets'
$out = Join-Path $src 'frames'

# 1) rebuild v1 contact sheet without black padding
$in  = Join-Path $src 'x-video-1-11s.mp4'
$dst = Join-Path $out 'v1-contact.jpg'
$font = 'C\:/Windows/Fonts/msyh.ttc'
$vf  = "fps=1,scale=480:-1,drawtext=fontfile='$font':text='%{pts\:hms}':x=10:y=10:fontsize=28:fontcolor=white:box=1:boxcolor=black@0.7,tile=3x4"
& $ff -y -hide_banner -loglevel error -i $in -vf $vf -frames:v 1 -q:v 3 $dst
Write-Output "v1-contact exit=$LASTEXITCODE"

# 2) vertical 1080x1920 layout mock with blurred background fill
$fc = '[0:v]split[a][b];[a]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,gblur=sigma=45[bg];[b]scale=1080:-2[fg];[bg][fg]overlay=(W-w)/2:(H-h)/2'

$in  = Join-Path $src 'x-video-2-18s.mp4'
$dst = Join-Path $out 'v2-vertical-mock.jpg'
& $ff -y -hide_banner -loglevel error -i $in -ss 9.5 -filter_complex $fc -frames:v 1 -q:v 3 $dst
Write-Output "v2-vertical-mock exit=$LASTEXITCODE"

$in  = Join-Path $src 'x-video-1-11s.mp4'
$dst = Join-Path $out 'v1-vertical-mock.jpg'
& $ff -y -hide_banner -loglevel error -i $in -ss 3.0 -filter_complex $fc -frames:v 1 -q:v 3 $dst
Write-Output "v1-vertical-mock exit=$LASTEXITCODE"

# 3) frame from the reference video showing the author reply
$ref = Join-Path $src 'ref-geektech-douyin.mp4'
& $ff -hide_banner -i $ref 2>&1 | Select-String -Pattern 'Stream #0:0'
$dst = Join-Path $out 'ref-wrongpath-raw.jpg'
& $ff -y -hide_banner -loglevel error -i $ref -ss 2.0 -frames:v 1 -q:v 2 $dst
Write-Output "ref-wrongpath-raw exit=$LASTEXITCODE"

Get-ChildItem $out | Select-Object Name, Length | Format-Table -AutoSize | Out-String
