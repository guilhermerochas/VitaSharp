# Runs the firmware's own Content Manager (NPXS10026, the shell and libmtp) against the test suite's scripted PC, on
# 127.0.0.1 only and without a window: search, pair, copy the test game with its save to the PC, list it, copy it back.
# With "backup" it makes a system backup instead, lists it, deletes it and restores it, all in the copied data.
# After each step it prints the first refused call or function with no implementation. Same as
# build/content-manager-run.sh.
# Usage: build/content-manager-run.ps1 <data folder> <VitaSharpTest.vpk> <new output folder> [backup]
#   data folder: a VitaSharp data folder with the firmware installed; only read, its firmware is copied.
#   output folder: gets report.txt (the steps), vitasharp.log, shots/, the PC's files (pc/) and the copied data.
# The build comes first; the run itself ends in at most 10 minutes and stops only the emulator it started.
# Requirements: the .NET SDK, a Vulkan device, an OCR (docs/notes/screens.md), port 9309 free (QCMA closed) and port 999.
param(
    [Parameter(Position = 0)][string]$Data,
    [Parameter(Position = 1)][string]$Vpk,
    [Parameter(Position = 2)][string]$Out,
    [Parameter(Position = 3)][ValidateSet('', 'backup')][string]$Part = '',
    [switch]$Help
)
$ErrorActionPreference = 'Stop'
$testName = if ($Part -eq 'backup') { 'ContentManagerRealRun.TheContentManagerBacksUp' } else { 'ContentManagerRealRun.TheContentManagerCopies' }
if ($Help -or -not $Data -or -not $Vpk -or -not $Out) {
    Get-Content $PSCommandPath -TotalCount 10 | ForEach-Object { $_ -replace '^# ?', '' }
    if ($Help) { exit 0 }
    exit 2
}
if (-not (Test-Path ([System.IO.Path]::Combine($Data, 'fs', 'vs0')) -PathType Container)) {
    Write-Host "content-manager-run: no firmware in $Data (fs/vs0)"
    exit 2
}
if (-not (Test-Path $Vpk -PathType Leaf)) {
    Write-Host "content-manager-run: no VPK at $Vpk (build it with tests/VitaSharp.TestGame/build.ps1)"
    exit 2
}
if (Test-Path $Out) {
    Write-Host "content-manager-run: $Out exists: give a new folder"
    exit 2
}
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$project = [System.IO.Path]::Combine($PSScriptRoot, '..', 'tests', 'VitaSharp.Tests')
$log = Join-Path $Out 'test.log'
$report = Join-Path $Out 'report.txt'
$env:VITASHARP_TEST_INSTALLED_DATA = (Resolve-Path $Data).Path
$env:VITASHARP_TESTGAME_VPK = (Resolve-Path $Vpk).Path
$env:VITASHARP_TEST_CONTENT_MANAGER_RUN = $Out
$env:DOTNET_DbgEnableMiniDump = '0'
$ErrorActionPreference = 'Continue'
& dotnet test $project -c Release -m:2 -p:UseSharedCompilation=false -p:VitaSharpFastBuild=true -o (Join-Path $Out 'bin') `
    --filter "FullyQualifiedName~$testName" *> $log
$status = $LASTEXITCODE
if (-not (Test-Path $report)) {
    Write-Host 'content-manager-run: the run did not start:'
    Get-Content $log -Tail 30
    exit 1
}
Get-Content $report
if ($status -ne 0) {
    Write-Host "content-manager-run: stopped before the end (log $(Join-Path $Out 'vitasharp.log'), screens $(Join-Path $Out 'shots'))"
    exit 1
}
Write-Host 'content-manager-run: ok'
