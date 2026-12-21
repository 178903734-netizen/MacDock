# 仅构建系统通道独立自检入口（SystemBridgeTest），在独立测试管道上真实走 apps.open。
# 不启动 Dock 本体、不抢单实例锁、不碰主实例的 MacDock.System.v1 管道。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'build\system-bridge-tests'
$project = Join-Path $root 'prototype\MacDockPrototype.csproj'
$targets = Join-Path $PSScriptRoot 'SystemBridge.targets'
dotnet build $project --no-restore -o $out -p:PublishReadyToRun=false `
    -p:StartupObject=MacDockPrototype.SystemBridgeTest "-p:CustomAfterMicrosoftCommonTargets=$targets" `
    -p:IntermediateOutputPath=obj/bridge-test/
if ($LASTEXITCODE -ne 0) { throw "编译测试失败" }
$process = Start-Process -FilePath (Join-Path $out 'MacDockPrototype.exe') -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(120000)) { throw "测试超时" }
Get-Content -LiteralPath (Join-Path $out 'test.log')
if ($process.ExitCode -ne 0) { throw "系统通道测试失败" }
