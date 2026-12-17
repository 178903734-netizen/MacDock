param([switch]$Frames, [string]$MiniCodeRoot)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'build\IslandTests'
$project = Join-Path $root 'prototype\MacDockPrototype.csproj'
$targets = Join-Path $PSScriptRoot 'Island.targets'
dotnet build $project --no-restore -o $out -p:PublishReadyToRun=false -p:StartupObject=MacDockPrototype.IslandTest "-p:CustomAfterMicrosoftCommonTargets=$targets" -p:IntermediateOutputPath=obj/IslandTests/ -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw "Island build failed" }
$options = @('--test')
if ($Frames) { $options += '--frames' }
if ($MiniCodeRoot) {
    $peer = Join-Path $PSScriptRoot 'island-peer.cjs'
    $module = Join-Path $MiniCodeRoot 'client\island-client.js'
    $options += @('--peer', ('"' + $peer + '"'), ('"' + $module + '"'))
}
$process = Start-Process -FilePath (Join-Path $out 'MacDockPrototype.exe') -ArgumentList $options -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(90000)) { throw "Test timeout" }
Get-Content -LiteralPath (Join-Path $out 'test.log') -Encoding utf8
if ($process.ExitCode -ne 0) { throw "Island tests failed" }
