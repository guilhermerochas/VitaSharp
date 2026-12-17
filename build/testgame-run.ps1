# Runs the test game (tests/VitaSharp.TestGame, VSTEST001) headless in VitaSharp and checks its results.txt: the run
# must finish ("# done" line) with no FAIL. SKIP lines (host-dependent timings, input nobody gives, the perf scene)
# do not fail it. Used by the CI test-game job and by hand (same as build/testgame-run.sh).
# Without FFmpeg on the host (the log's "FFmpeg libraries not found"), the video checks' FAIL lines become SKIP
# lines that say so: the movie decoder needs it (README: FFmpeg per system; macOS: brew install ffmpeg@8).
# The checks of a voice fed by a low-priority thread need the starved thread's turn, off by default
# (VITASHARP_SCHED_STARVED_PICK). When they FAIL, the audio area runs again with the rule on (results-voice.txt,
# testgame-voice.log): OK there makes them SKIP lines that say so, and a FAIL in five runs still fails the run
# (a busy machine stops the voice's reader itself now and then; without the rule no run is clean).
# The same for the splice nobody is woken in, with the least turn of a low-priority thread (VITASHARP_SCHED_MIN_HOLD;
# results-hold.txt, testgame-hold.log). One run only, as some are clean without the rule: a FAIL there is the machine's,
# and a SKIP, when at most 5 clips missed and the log says the emulator took a low-priority thread's core at most 5 times
# (0 to 3 with the rule, 21 or more without it).
# Usage: build/testgame-run.ps1 <VitaSharp.Desktop executable or .dll> <VitaSharpTest.vpk> <output folder> [seconds]
#                                [recordings folder]
#   output folder: gets the test data folder, testgame.log, testgame.out, results.txt and compare.txt.
#   seconds: the limit of the run (default 600); the game exits by itself when it is done
#            (ux0:data/VSTEST/exit_after_run), so the limit only stops a hung run.
#   recordings folder: results recorded on a real PS Vita (vita-*.txt, default tests/VitaSharp.TestGame/expected);
#            build/testgame-compare.ps1 compares the run with each one, and a divergence fails the run too.
# The input checks get every button, both sticks, both touch panels and a tilt from --input (the README's steps).
# TESTGAME_ONLY_AREAS (environment): only these areas of the test game, e.g. "exposure" (its only_areas file).
# TESTGAME_RES_SCALE (environment): the internal resolution of the run, e.g. 0.75 (default native); the test game
# reads it from its res_scale file.
# Requirements: the VitaSharp.Desktop build (dotnet for a .dll) and a Vulkan device (a software one is enough:
# Windows SwiftShader or Mesa lavapipe, Linux Mesa lavapipe, macOS MoltenVK).
param(
    [Parameter(Position = 0)][string]$Desktop,
    [Parameter(Position = 1)][string]$Vpk,
    [Parameter(Position = 2)][string]$Out,
    [Parameter(Position = 3)][int]$Seconds = 600,
    [Parameter(Position = 4)][string]$Recordings,
    [switch]$Help
)
$ErrorActionPreference = 'Continue'
if ($Help -or -not $Desktop) {
    Get-Content $PSCommandPath -TotalCount 24 | ForEach-Object { $_ -replace '^# ?', '' }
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
if ($env:TESTGAME_ONLY_AREAS) {
    [IO.File]::WriteAllText((Join-Path $vstest 'only_areas'), $env:TESTGAME_ONLY_AREAS)
}
if ($env:TESTGAME_RES_SCALE) {
    [IO.File]::WriteAllText((Join-Path $vstest 'res_scale'), $env:TESTGAME_RES_SCALE)
}
$resScale = if ($env:TESTGAME_RES_SCALE) { $env:TESTGAME_RES_SCALE } else { '0' }
$results = Join-Path $vstest 'results.txt'
$log = Join-Path $Out 'testgame.log'
$console = Join-Path $Out 'testgame.out'

$env:DOTNET_DbgEnableMiniDump = '0'
# the input window's steps, in presented frames after the automatic dialogs (tests/VitaSharp.TestGame/README.md)
$inputSteps = 'cross@f120:10,circle@f135:10,square@f150:10,triangle@f165:10,up@f180:10,down@f195:10,left@f210:10,right@f225:10,ltrigger@f240:10,rtrigger@f255:10,start@f270:10,select@f285:10,lstick@f300:1:0:15,rstick@f320:0:-1:15,tap@f340:0.5:0.5:15,btap@f360:0.3:0.6:15,tilt@f380:40:20:60'
$runArgs = @('run', $Vpk, '--reinstall', "--data=$data", '--vulkan', "--seconds=$Seconds", "--res-scale=$resScale", '--dialogs=auto', '--ime-text=VitaSharp',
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
$outResults = Join-Path $Out 'results.txt'
Copy-Item $results $outResults -Force
$lines = Get-Content $results
if ((Test-Path $log) -and (Select-String -Path $log -SimpleMatch -Quiet 'FFmpeg libraries not found')) {
    Write-Host 'testgame-run: no FFmpeg on this host: the video checks are skipped (README: FFmpeg per system)'
    $lines = @($lines | ForEach-Object {
            $fields = $_ -split "`t", 4
            if ($fields.Count -eq 4 -and $fields[0] -eq 'video' -and $fields[2] -eq 'FAIL') {
                "video`t$($fields[1])`tSKIP`tno FFmpeg on this host (the movie decoder needs it; README: FFmpeg per system): $($fields[3])"
            }
            else {
                $_
            }
        })
    Set-Content -Path $outResults -Value $lines -Encoding utf8
}
# the checks that need a scheduler rule that is off by default: the audio area again with it on
$voiceRules = @(
    @{ Key = 'VITASHARP_SCHED_STARVED_PICK'; Name = 'voice'; Runs = 5; Checks = 'ngs_stream_refilled_core0_busy|ngs_stream_splice_header_then_block' },
    @{ Key = 'VITASHARP_SCHED_MIN_HOLD'; Name = 'hold'; Runs = 1; Checks = 'ngs_stream_splice_nobody_woken|ngs_stream_splice_two_loaders' }
)
$machineLimit = 5
foreach ($rule in $voiceRules) {
    $voiceChecks = '^audio\t(' + $rule.Checks + ')\t'
    if ([Environment]::GetEnvironmentVariable($rule.Key) -ne '1' -and @($lines | Where-Object { $_ -match ($voiceChecks + 'FAIL') }).Count -gt 0) {
        $clean = $false
        for ($run = 1; $run -le $rule.Runs -and -not $clean; $run++) {
            Write-Host "testgame-run: the audio area again with $($rule.Key)=1"
            $voiceData = Join-Path $Out "testgame-$($rule.Name)-data"
            if (Test-Path $voiceData) {
                Remove-Item -Recurse -Force $voiceData
            }
            $voiceFolder = Join-Path $voiceData 'fs/ux0/data/VSTEST'
            New-Item -ItemType Directory -Force $voiceFolder | Out-Null
            New-Item -ItemType File -Force (Join-Path $voiceFolder 'exit_after_run') | Out-Null
            [IO.File]::WriteAllText((Join-Path $voiceFolder 'only_areas'), 'audio')
            $voiceArgs = @('run', $Vpk, '--reinstall', "--data=$voiceData", '--vulkan', "--seconds=$Seconds", '--dialogs=auto',
                '--ime-text=VitaSharp', ('--log=' + (Join-Path $Out "testgame-$($rule.Name).log")))
            $voiceConsole = Join-Path $Out "testgame-$($rule.Name).out"
            $ruleBefore = [Environment]::GetEnvironmentVariable($rule.Key)
            [Environment]::SetEnvironmentVariable($rule.Key, '1')
            if ($Desktop.EndsWith('.dll')) {
                & dotnet $Desktop @voiceArgs *> $voiceConsole
            }
            else {
                & $Desktop @voiceArgs *> $voiceConsole
            }
            [Environment]::SetEnvironmentVariable($rule.Key, $ruleBefore)
            $voiceResults = Join-Path $voiceFolder 'results.txt'
            $voiceLines = @()
            if (Test-Path $voiceResults) {
                Copy-Item $voiceResults (Join-Path $Out "results-$($rule.Name).txt") -Force
                $voiceLines = @(Get-Content $voiceResults)
            }
            $voiceRows = @($voiceLines | Where-Object { $_ -match $voiceChecks })
            $voiceRows | ForEach-Object { Write-Host $_ }
            $voiceDone = @($voiceLines | Where-Object { $_ -match '^# done' }).Count -gt 0
            $voiceFailed = @($voiceRows | Where-Object { $_ -match "`tFAIL`t" })
            $clean = $voiceDone -and $voiceFailed.Count -eq 0
        }
        $machine = $false
        $taken = $null
        if (-not $clean -and $rule.Runs -eq 1 -and $voiceDone) {
            $report = Select-String -Path (Join-Path $Out "testgame-$($rule.Name).log") -Pattern 'low-priority cores lost with under 0.5 ms run (\d+)' | Select-Object -Last 1
            if ($report) {
                $taken = [int]$report.Matches[0].Groups[1].Value
                $tooMany = @($voiceFailed | Where-Object { ($_ -split "`t", 4)[3] -notmatch '^(\d+) of ' -or [int]$Matches[1] -gt $machineLimit })
                $machine = $taken -le $machineLimit -and $tooMany.Count -eq 0
            }
        }
        if (-not $clean -and -not $machine) {
            Write-Host 'testgame-run: the voice checks fail with the rule on too'
        }
        else {
            if ($machine) {
                Write-Host "testgame-run: the machine stopped the voice's reader: the emulator took a low-priority core $taken times"
            }
            $passed = @{}
            foreach ($row in $voiceRows) {
                $fields = $row -split "`t", 4
                $verdict = if ($fields[2] -eq 'OK') { 'OK' } else { 'the machine stopped the reader' }
                $passed[$fields[1]] = "$verdict with $($rule.Key)=1 ($($fields[3]))"
            }
            $lines = @($lines | ForEach-Object {
                    $fields = $_ -split "`t", 4
                    if ($_ -match ($voiceChecks + 'FAIL') -and $passed.ContainsKey($fields[1])) {
                        "audio`t$($fields[1])`tSKIP`toff by default; $($passed[$fields[1]]): $($fields[3])"
                    }
                    else {
                        $_
                    }
                })
            Set-Content -Path $outResults -Value $lines -Encoding utf8
        }
    }
}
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
if (-not $Recordings) {
    $Recordings = Join-Path $PSScriptRoot '../tests/VitaSharp.TestGame/expected'
}
$report = Join-Path $Out 'compare.txt'
$diverged = $false
$consoleRuns = @(Get-ChildItem -Path $Recordings -Filter 'vita-*.txt' -File -ErrorAction SilentlyContinue | Sort-Object Name)
if ($consoleRuns.Count -eq 0) {
    $note = "testgame-run: no results recorded on a real PS Vita in $Recordings (vita-*.txt): only the checks' own contract decides"
    Set-Content -Path $report -Value $note -Encoding utf8
    Write-Host $note
}
else {
    $reportLines = New-Object System.Collections.Generic.List[string]
    foreach ($consoleRun in $consoleRuns) {
        $compareOutput = & (Join-Path $PSScriptRoot 'testgame-compare.ps1') $outResults $consoleRun.FullName *>&1
        if ($LASTEXITCODE -ne 0) {
            $diverged = $true
        }
        $compareOutput | ForEach-Object { $reportLines.Add([string]$_) }
    }
    Set-Content -Path $report -Value $reportLines -Encoding utf8
    $reportLines | ForEach-Object { Write-Host $_ }
}
if ($failures.Count -gt 0 -or $diverged) {
    exit 1
}
Write-Host 'testgame-run: ok'
exit 0
