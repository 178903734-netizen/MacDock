# 仅构建独立测试入口，在 build 下创建合成桌面和预览，不启动生产 App。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'build\desktop-stack-tests'
$project = Join-Path $root 'prototype\MacDockPrototype.csproj'
$targets = Join-Path $PSScriptRoot 'DesktopStack.targets'
dotnet build $project --no-restore -o $out -p:PublishReadyToRun=false `
    -p:StartupObject=MacDockPrototype.DesktopStackTest "-p:CustomAfterMicrosoftCommonTargets=$targets" `
    -p:IntermediateOutputPath=obj/stack-test/
if ($LASTEXITCODE -ne 0) { throw "编译测试失败" }
$process = Start-Process -FilePath (Join-Path $out 'MacDockPrototype.exe') -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(120000)) { throw "测试超时" }
Get-Content -LiteralPath (Join-Path $out 'test.log')
if ($process.ExitCode -ne 0) { throw "桌面文件测试失败" }
