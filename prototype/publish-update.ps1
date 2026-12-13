# MacDock 本地推送更新：一条命令把新版本发到 OSS
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File publish-update.ps1
#   powershell ... -File publish-update.ps1 -Notes "修复 xxx"
#   powershell ... -File publish-update.ps1 -SkipUpload      # 只构建+生成清单，自己手动传
#
# 做的事（顺序不能改）：
#   1. 读 version.txt → 构建安装包
#   2. 算 sha256 + size
#   3. 生成 update.json
#   4. 先传 exe，确认能下载，最后传 update.json
#
# 为什么必须"先传 exe 再传清单"：反过来的话客户端立刻看到新版本号，
# 但那时 exe 还没到位 → 全部 404。反过来坏情况只是晚几分钟可更新，无害。

param(
    [string]$Notes = "",
    # 发布版本号（如 1.0.1）。不传就用 version.txt 的本地打包版本：
    # 本地打包固定 1.0.0，上传版本从 1.0.1 起递增。
    [string]$Version = "",
    # 发布号自动递增：读线上清单的 version，patch+1（1.0.4 → 1.0.5）。推荐用它，不用记数字。
    [switch]$NextPatch,
    [switch]$SkipUpload,
    [string]$Osutil = "",
    [string]$Bucket = "macdock-dl",
    [string]$Endpoint = "oss-cn-heyuan.aliyuncs.com"
)

$ErrorActionPreference = 'Stop'

$protoDir  = $PSScriptRoot                      # prototype\
$installer = Join-Path $protoDir 'installer'
$distDir   = Join-Path $installer 'dist'
$versionFile = Join-Path $protoDir 'version.txt'

# ── 1. 版本号 ─────────────────────────────────────────────
if (!(Test-Path $versionFile)) { throw "缺少 $versionFile" }
$localVersion = (Get-Content $versionFile -Raw).Trim()

if ($Version -and $NextPatch) { throw "-Version 和 -NextPatch 只能给一个" }
if (!$Version -and !$NextPatch) {
    throw @"
发布必须显式指定版本号，二选一：
  -NextPatch           线上版本 patch+1（推荐，不用记数字）
  -Version 1.0.5       指定版本号（必须大于线上版本）

version.txt 里的 $localVersion 只是本地打包版本，拿它发布会让线上版本号回退。
"@
}

# 线上清单是"已经发到哪个版本"的唯一权威，也是版本号校验的基准
$manifestUrl = "https://$Bucket.$Endpoint/update.json"
try {
    $online = Invoke-RestMethod -Uri $manifestUrl -Headers @{ 'Cache-Control' = 'no-store' } -TimeoutSec 20
}
catch {
    throw "读不到线上清单 $manifestUrl，无法确定版本号（网络/ossutil 是否可用？）：$($_.Exception.Message)"
}
if (!$online.version) { throw "线上清单里没有 version 字段：$manifestUrl" }
$onlineVersion = [string]$online.version
Write-Host "== 线上版本 $onlineVersion（$($online.publishedAt)）==" -ForegroundColor DarkGray

if ($NextPatch) {
    $v = [version]$onlineVersion
    $version = "$($v.Major).$($v.Minor).$($v.Build + 1)"
    Write-Host "   -NextPatch：$onlineVersion → $version"
} else {
    $version = $Version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "版本号必须是 x.y.z，当前是 '$version'" }
    if ([version]$version -le [version]$onlineVersion) {
        throw "版本号 $version 必须大于线上版本 $onlineVersion，否则已装用户永远收不到更新。想自动加一版用 -NextPatch。"
    }
    Write-Host "   -Version：$version（大于线上 $onlineVersion）"
}

Write-Host "== 发布版本 $version ==" -ForegroundColor Cyan

# ── 2. 构建安装包 ─────────────────────────────────────────
Write-Host "`n== 1/4 构建安装包 ==" -ForegroundColor Cyan
& (Join-Path $installer 'build-installer.ps1') -Version $version
if ($LASTEXITCODE -ne 0) { throw "安装包构建失败" }

$setup = Join-Path $distDir "MacDock-Setup-$version.exe"
if (!(Test-Path $setup)) { throw "构建后找不到 $setup" }

$size = (Get-Item $setup).Length
$sha  = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "   文件：$setup"
Write-Host "   大小：$size 字节（$([Math]::Round($size/1MB,2)) MB）"
Write-Host "   sha256：$sha"

$setupName = Split-Path $setup -Leaf

# ── 3. 生成清单 ───────────────────────────────────────────
Write-Host "`n== 2/4 生成 update.json ==" -ForegroundColor Cyan

$manifest = [ordered]@{
    schema      = 1
    version     = $version
    minVersion  = "1.0.0"
    publishedAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    mandatory   = $false
    notes       = $Notes
    file        = [ordered]@{
        name    = $setupName
        size    = $size
        sha256  = $sha
        mirrors = @("https://$Bucket.$Endpoint/$setupName")
    }
}

$manifestPath = Join-Path $distDir 'update.json'
# 必须写【无 BOM】的 UTF-8。Set-Content -Encoding utf8 在 PowerShell 5.1 会给文件加 EF BB BF，
# 而客户端用 System.Text.Json 解析，BOM 会让它直接抛异常 —— 全量客户端就查不到更新了。
$jsonText = $manifest | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($manifestPath, $jsonText, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "   清单：$manifestPath"
Get-Content $manifestPath | Write-Host

# ── 4. 上传 ───────────────────────────────────────────────
if ($SkipUpload) {
    Write-Host "`n== 3/4 跳过上传（-SkipUpload）==" -ForegroundColor Yellow
    Write-Host @"

手动上传步骤（阿里云 OSS 控制台）：
  1. 打开 https://oss.console.aliyun.com/bucket/oss-cn-heyuan/macdock-dl/object
  2. 点「上传文件」→「扫描文件」→ 选 $setup
  3. 传完确认大小 = $size
  4. 再上传 $manifestPath
  5. 浏览器打开 https://$Bucket.$Endpoint/update.json 确认能看到 version = $version

"@
    exit 0
}

Write-Host "`n== 3/4 上传到 OSS ==" -ForegroundColor Cyan

# 找 ossutil
$oss = $Osutil
if (-not $oss) {
    foreach ($c in @('ossutil', 'ossutil64', 'ossutil.exe')) {
        $cmd = Get-Command $c -ErrorAction SilentlyContinue
        if ($cmd) { $oss = $cmd.Source; break }
    }
}
if (-not $oss) {
    Write-Warning "找不到 ossutil。请先安装并配置："
    Write-Host @"
  下载 https://help.aliyun.com/zh/oss/developer-reference/ossutil
  安装后执行：ossutil config       （填 AccessKey / Endpoint=$Endpoint）

或者用 -SkipUpload 走控制台手动上传。

"@
    exit 1
}

Write-Host "   使用 $oss"

# 关键顺序：先 exe，后清单
Write-Host "   → 上传安装包…"
& $oss cp $setup "oss://$Bucket/$setupName" -f
if ($LASTEXITCODE -ne 0) { throw "安装包上传失败" }

Write-Host "   → 上传清单…"
& $oss cp $manifestPath "oss://$Bucket/update.json" -f
if ($LASTEXITCODE -ne 0) { throw "清单上传失败" }

# ── 5. 校验 ───────────────────────────────────────────────
Write-Host "`n== 4/4 校验线上内容 ==" -ForegroundColor Cyan

$manifestUrl = "https://$Bucket.$Endpoint/update.json"
$exeUrl      = "https://$Bucket.$Endpoint/$setupName"

try {
    $online = Invoke-RestMethod -Uri $manifestUrl -Headers @{ 'Cache-Control' = 'no-store' } -TimeoutSec 20
    if ($online.version -ne $version) {
        throw "线上清单版本是 $($online.version)，期望 $version（可能有缓存，稍等再试）"
    }
    Write-Host "   ✓ 清单可访问，version = $($online.version)" -ForegroundColor Green
}
catch {
    throw "线上清单校验失败：$($_.Exception.Message)"
}

try {
    $head = Invoke-WebRequest -Uri $exeUrl -Method Head -TimeoutSec 25
    $len = $head.Headers['Content-Length']
    if ($len -and [long]$len -ne $size) {
        throw "线上 exe 大小 $len，期望 $size"
    }
    Write-Host "   ✓ 安装包可访问，大小 = $len" -ForegroundColor Green
}
catch {
    throw "线上安装包校验失败：$($_.Exception.Message)"
}

Write-Host "`n== 发布完成 ==" -ForegroundColor Green
Write-Host "版本：$version"
Write-Host "清单：$manifestUrl"
Write-Host "安装包：$exeUrl"
Write-Host "`n已安装的旧版本会在启动后 30~120 秒内自动检测到这次更新。" -ForegroundColor Cyan
