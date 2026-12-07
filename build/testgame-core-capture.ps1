# Runs the test game (tests/VitaSharp.TestGame, VSTEST001) through the libretro core twice, with "Gravar tudo" off and
# with it on for the whole run, and checks that the capture changes none of its results: build/testgame-compare.sh
# compares the two results.txt as a run is compared with a real console's (expected/volatile.txt is not compared).
# It is the suite's tests LibretroCoreTests.TheTestGame* (Category=Slow): that one, and the F8 capture of the files area
# saying how far each opened file was read (TheTestGameCaptureSaysHowFarEachFileWasRead).
# Same as build/testgame-core-capture.sh.
# Usage: build/testgame-core-capture.ps1 <VitaSharpTest.vpk> [output folder]
#   output folder: gets the test's build, its log (testgame-core-capture.log) and the trx (default a temporary folder).
# Requirements: the .NET SDK, bash, a Vulkan device (a software one is enough: Windows SwiftShader or Mesa lavapipe,
# Linux Mesa lavapipe, macOS MoltenVK) and shaderc; the VPK from tests/VitaSharp.TestGame/build.ps1 or the CI artifact
# testgame-vpk. A run takes a few minutes per pass.
param(
    [Parameter(Position = 0)][string]$Vpk,
    [Parameter(Position = 1)][string]$Out,
    [switch]$Help
)
$ErrorActionPreference = 'Stop'
$testName = 'LibretroCoreTests.TheTestGame'
if ($Help -or -not $Vpk) {
    Get-Content $PSCommandPath -TotalCount 11 | ForEach-Object { $_ -replace '^# ?', '' }
    if ($Help) { exit 0 }
    exit 2
}
if (-not (Test-Path $Vpk -PathType Leaf)) {
    Write-Host "testgame-core-capture: no VPK at $Vpk (build it with tests/VitaSharp.TestGame/build.ps1)"
    exit 2
}
$Vpk = (Resolve-Path $Vpk).Path
if (-not $Out) {
    $Out = Join-Path ([System.IO.Path]::GetTempPath()) ('testgame-core-capture-' + [guid]::NewGuid().ToString('N'))
}
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
Write-Host "testgame-core-capture: $Vpk -> $Out"
$log = Join-Path $Out 'testgame-core-capture.log'
$project = [System.IO.Path]::Combine($PSScriptRoot, '..', 'tests', 'VitaSharp.Tests')
$env:VITASHARP_TESTGAME_VPK = $Vpk
$env:DOTNET_DbgEnableMiniDump = '0'
$ErrorActionPreference = 'Continue'
& dotnet test $project -c Release -m:2 -p:UseSharedCompilation=false -o (Join-Path $Out 'bin') `
    --filter "FullyQualifiedName~$testName" --logger "trx;LogFileName=$(Join-Path $Out 'testgame-core-capture.trx')" *> $log
$status = $LASTEXITCODE
Get-Content $log -Tail 5
$text = Get-Content $log -Raw
if ($text -match 'Skipped|Ignorado' -and $text -notmatch 'Passed|Aprovado') {
    Write-Host 'testgame-core-capture: the test was skipped (see the log for what is missing)'
    exit 1
}
if ($status -ne 0) {
    Write-Host "testgame-core-capture: FAIL (log $log)"
    exit 1
}
Write-Host 'testgame-core-capture: ok'
