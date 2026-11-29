# Runs the test game (tests/VitaSharp.TestGame, VSTEST001) headless in VitaSharp and checks its results.txt: the run
# must finish ("# done" line) with no FAIL. SKIP lines (host-dependent timings, input nobody gives, the perf scene)
# do not fail it. Used by the CI test-game job and by hand (same as build/testgame-run.sh).
# Usage: build/testgame-run.ps1 <VitaSharp.Desktop executable or .dll> <VitaSharpTest.vpk> <output folder> [seconds]
#   output folder: gets the test data folder, testgame.log, testgame.out and results.txt.
#   seconds: the limit of the run (default 600); the game exits by itself when it is done
#            (ux0:data/VSTEST/exit_after_run), so the limit only stops a hung run.
# The input checks get every button, both sticks, both touch panels and a tilt from --input (the README's steps).
# Requirements: the VitaSharp.Desktop build (dotnet for a .dll) and a Vulkan device (a software one is enough:
# Windows SwiftShader or Mesa lavapipe, Linux Mesa lavapipe, macOS MoltenVK).
param(
    [Parameter(Position = 0)][string]$Desktop,
    [Parameter(Position = 1)][string]$Vpk,
    [Parameter(Position = 2)][string]$Out,
    [Parameter(Position = 3)][int]$Seconds = 600,
    [switch]$Help
)
$ErrorActionPreference = 'Continue'
if ($Help -or -not $Desktop) {
    Get-Content $PSCommandPath -TotalCount 10 | ForEach-Object { $_ -replace '^# ?', '' }
    if ($Help) { exit 0 }
    exit 2
}
if (-not (Test-Path $Desktop -PathType Leaf)) {
    Write-Host "testgame-run: no VitaSharp.Desktop at $Desktop"
    exit 2
}
if (-not (Test-Path $Vpk -PathType Leaf)) {
    Write-Host "testgame-run: no VPK at $Vpk (build it with tests/VitaSharp.TestGame/build.ps1)"
    exit 2
}
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$data = Join-Path $Out 'testgame-data'
if (Test-Path $data) {
    Remove-Item -Recurse -Force $data
}
$vstest = Join-Path $data 'fs/ux0/data/VSTEST'
New-Item -ItemType Directory -Force $vstest | Out-Null
New-Item -ItemType File -Force (Join-Path $vstest 'exit_after_run') | Out-Null
$results = Join-Path $vstest 'results.txt'
$log = Join-Path $Out 'testgame.log'
$console = Join-Path $Out 'testgame.out'

$env:DOTNET_DbgEnableMiniDump = '0'
# the input window's steps, in presented frames after the automatic dialogs (tests/VitaSharp.TestGame/README.md)
$inputSteps = 'cross@f60:10,circle@f75:10,square@f90:10,triangle@f105:10,up@f120:10,down@f135:10,left@f150:10,right@f165:10,ltrigger@f180:10,rtrigger@f195:10,start@f210:10,select@f225:10,lstick@f240:1:0:15,rstick@f260:0:-1:15,tap@f280:0.5:0.5:15,btap@f300:0.3:0.6:15,tilt@f320:40:20:60'
$runArgs = @('run', $Vpk, '--reinstall', "--data=$data", '--vulkan', "--seconds=$Seconds", '--dialogs=auto', '--ime-text=VitaSharp',
    "--input=$inputSteps", "--log=$log")
$watch = [Diagnostics.Stopwatch]::StartNew()
if ($Desktop.EndsWith('.dll')) {
    & dotnet $Desktop @runArgs *> $console
}
else {
    & $Desktop @runArgs *> $console
}
$code = $LASTEXITCODE
Write-Host "testgame-run: VitaSharp exit $code after $([int]$watch.Elapsed.TotalSeconds) s (log $log)"
if (-not (Test-Path $results)) {
    Write-Host 'testgame-run: no results.txt; the last lines of the log:'
    if (Test-Path $log) {
        Get-Content $log -Tail 40
    }
    else {
        Get-Content $console -Tail 40
    }
    exit 1
}
Copy-Item $results (Join-Path $Out 'results.txt') -Force
$lines = Get-Content $results
$failures = @($lines | Where-Object { $_ -match "`tFAIL`t" })
if ($failures.Count -gt 0) {
    Write-Host "testgame-run: $($failures.Count) FAIL:"
    $failures | ForEach-Object { Write-Host $_ }
}
$done = @($lines | Where-Object { $_ -match '^# done' })
if ($done.Count -eq 0) {
    Write-Host "testgame-run: the run did not finish (no '# done' line); the last results:"
    $lines | Select-Object -Last 10 | ForEach-Object { Write-Host $_ }
    exit 1
}
Write-Host $done[0]
if ($failures.Count -gt 0) {
    exit 1
}
Write-Host 'testgame-run: ok'
exit 0
