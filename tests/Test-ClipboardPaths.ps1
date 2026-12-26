# Build an isolated test entry to verify clipboard path parsing; never starts the production App.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'build\clipboard-path-tests'
$project = Join-Path $root 'prototype\MacDockPrototype.csproj'
$targets = Join-Path $PSScriptRoot 'Clipboard.targets'
dotnet build $project --no-restore -o $out -p:PublishReadyToRun=false `
    -p:StartupObject=MacDockPrototype.ClipboardPathTest "-p:CustomAfterMicrosoftCommonTargets=$targets" `
    -p:IntermediateOutputPath=obj/clip-test/
if ($LASTEXITCODE -ne 0) { throw "test build failed" }
$process = Start-Process -FilePath (Join-Path $out 'MacDockPrototype.exe') -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(120000)) { throw "test timed out" }
Get-Content -LiteralPath (Join-Path $out 'test.log')
if ($process.ExitCode -ne 0) { throw "clipboard path parsing test failed" }
