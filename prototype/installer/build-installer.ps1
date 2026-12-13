# MacDock 打包脚本：主程序 → payload.zip → 卸载程序 → setup.exe
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File installer\build-installer.ps1
#
# 产物：installer\dist\MacDock-Setup-1.0.0.exe（双击即可安装）
# 说明：框架依赖（需要 .NET 8 桌面运行时），装出来约 28 MB，启动快，不需要每次开机自解压。

param(
    # 发布用版本号（如 1.0.1）。不传就用 version.txt 里的本地打包版本。
    # 传了则用 -p:Version 覆盖三个工程的程序集版本，不动 version.txt：
    # 本地打包固定 1.0.0，上传版本按 1.0.1、1.0.2 递增。
    [string]$Version = "",
    # 自包含打包：把 .NET 8 运行时一起塞进安装包，目标机不装 .NET 8 也能用。
    # 三个工程（主程序 / 卸载器 / 安装器）都得自包含——只要有一个是框架依赖，
    # 没装运行时的机器就在那一步打不开（安装器打不开等于安装包废了）。
    # 代价是体积：约 10.5 MB → 200 MB 量级，所以给网盘下载单独出一个 -full 包。
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'

# $PSScriptRoot 在某些调用方式（被别的脚本 & 调用、或相对路径 -File）下会是空串，
# 这里兜一手：取不到就用 $MyInvocation 里的脚本路径，再不行就用当前目录。
$scriptDir = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($scriptDir)) {
    $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
}
if ([string]::IsNullOrWhiteSpace($scriptDir)) {
    $scriptDir = (Get-Location).Path
}
Write-Host "脚本目录：$scriptDir"

$root      = Split-Path -Parent $scriptDir          # D:\MacDock\prototype（仓库根）
$protoDir  = $root
$stageDir  = Join-Path $scriptDir 'stage'
$appDir    = Join-Path $stageDir 'app'
$uninstDir = Join-Path $stageDir 'uninstall'
$setupDir  = Join-Path $stageDir 'setup'
$payload   = Join-Path $scriptDir 'MacDockSetup\payload'
$distDir   = Join-Path $scriptDir 'dist'

# 版本号：默认取 prototype\version.txt（本地打包版本）；
# 传 -Version 时用它覆盖构建（本地固定 1.0.0，上传版本从 1.0.1 起）。
$versionFile = Join-Path $protoDir 'version.txt'
if (!(Test-Path $versionFile)) { throw "缺少版本号文件：$versionFile" }
$localVersion = (Get-Content $versionFile -Raw).Trim()
# 注意：PowerShell 变量名不区分大小写，$version 与 param 的 $Version 是同一个变量。
# 一旦执行下面的赋值，"是否传了 -Version" 就再也判断不出来 —— 所以先记一个布尔。
$isReleaseBuild = [bool]$Version
$version = if ($isReleaseBuild) { $Version } else { $localVersion }
if ($version -notmatch '^\d+\.\d+\.\d+') { throw "版本号不符合 x.y.z：'$version'" }
if ($isReleaseBuild) {
    Write-Host "版本号：$version（-Version 指定；本地 version.txt 仍为 $localVersion）"
} else {
    Write-Host "版本号：$version（来自 version.txt）"
}

# 自包含开关：三个工程必须一致（主程序、卸载器、安装器）。只要有一个是框架依赖，
# 没装 .NET 8 的机器就会在那一步打不开 —— 安装器打不开等于整包废掉。
$scFlag    = if ($SelfContained) { 'true' } else { 'false' }
$outSuffix = if ($SelfContained) { '-full' } else { '' }
# 本地打包（没传 -Version）时文件名带时间戳，同一天打多次也不会互相覆盖：
#   MacDock-Setup-1.0.0+20261213-1502.exe
# 传 -Version（发布构建）时保持精确文件名 —— publish-update.ps1 按这个名字找包。
$outStamp  = if ($isReleaseBuild) { '' } else { '+{0:yyyyMMdd-HHmm}' -f (Get-Date) }
if ($SelfContained) {
    Write-Host '自包含模式：三个工程都带 .NET 8 运行时，体积大，目标机无需安装运行时' -ForegroundColor Yellow
}

Write-Host '== 1/5 编译并发布 MacDock 主程序 =='
if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
dotnet publish (Join-Path $protoDir 'MacDockPrototype.csproj') -c Release -r win-x64 --self-contained $scFlag -o $appDir "-p:Version=$version"
if ($LASTEXITCODE -ne 0) { throw '主程序编译失败' }

# 调试符号不进安装包
Get-ChildItem $appDir -Filter *.pdb -Recurse | Remove-Item -Force

Write-Host '== 2/5 打包 payload.zip =='
if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
New-Item -ItemType Directory -Path $payload -Force | Out-Null
$zip = Join-Path $payload 'payload.zip'
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $appDir '*') -DestinationPath $zip -CompressionLevel Optimal
$zipMB = [Math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "   payload.zip = $zipMB MB"

Write-Host '== 3/5 编译卸载程序 =='
if (Test-Path $uninstDir) { Remove-Item $uninstDir -Recurse -Force }
dotnet publish (Join-Path $PSScriptRoot 'MacDockUninstall\MacDockUninstall.csproj') -c Release -r win-x64 --self-contained $scFlag -o $uninstDir "-p:Version=$version"
if ($LASTEXITCODE -ne 0) { throw '卸载程序编译失败' }
Copy-Item (Join-Path $uninstDir 'MacDockUninstall.exe') (Join-Path $payload 'MacDockUninstall.exe') -Force

Write-Host '== 4/5 编译 setup.exe（内嵌 payload）=='
if (Test-Path $setupDir) { Remove-Item $setupDir -Recurse -Force }
dotnet publish (Join-Path $PSScriptRoot 'MacDockSetup\MacDockSetup.csproj') -c Release -r win-x64 --self-contained $scFlag -o $setupDir "-p:Version=$version"
if ($LASTEXITCODE -ne 0) { throw '安装程序编译失败' }

Write-Host '== 5/5 输出到 dist =='
New-Item -ItemType Directory -Path $distDir -Force | Out-Null
$out = Join-Path $distDir ("MacDock-Setup-$version$outStamp$outSuffix.exe")
Copy-Item (Join-Path $setupDir 'MacDockSetup.exe') $out -Force
$mb = [Math]::Round((Get-Item $out).Length / 1MB, 1)
Write-Host "完成：$out （$mb MB）"
