# GPU bench on a USB-connected Android phone with the developer APK (-p:VitaSharpDeveloper=true): pushes the fixtures and
# variants, runs every (fixture, variant) ROUNDS times interleaved A/B/B/A (one process per run, REPS timed repetitions
# each), pulls the results and prints fixture x variant -> median GPU ms, spread and delta (docs/notes/developer-tools.md).
# Usage: build/android-bench.ps1 FIXTURES VARIANTS [ROUNDS] [REPS]   (same as build/android-bench.sh)
#   FIXTURES, VARIANTS: comma-separated names (BenchDir/fixtures/NAME.vsgd, BenchDir/variants/NAME; "base" = none).
#   -BenchDir (default ./bench), -Param (more bench parameters, ';'-separated), -Perf (vitasharp-perf executable for
#   the table; default dotnet run of tools/VitaSharp.PerfTools with -p:VitaSharpDeveloper=true), -Scenes (default 3).
# Matrix mode: build/android-bench.ps1 -Matrix FILE   pushes FILE (docs/android/README.md "Modo bancada") to
#   bench/matrix/NAME.txt and has the app run it by itself (every game x variant x boot, cold starts, gameplay found by
#   the [input-wait] state), waits for it, pulls bench/matrix/results/NAME_RUN.* into BenchDir/matrix/results and
#   prints the summary.
param(
    [string]$Fixtures = '',
    [string]$Variants = '',
    [int]$Rounds = 4,
    [int]$Reps = 3,
    [string]$BenchDir = (Join-Path (Get-Location) 'bench'),
    [string]$Param = '',
    [string]$Perf = '',
    [int]$Scenes = 3,
    # last, so FIXTURES VARIANTS ROUNDS REPS keep their positions
    [string]$Matrix = ''
)
$ErrorActionPreference = 'Stop'
# the usage is checked before anything talks to the phone (the screen watchdog, adb)
if (-not $Matrix -and (-not $Fixtures -or -not $Variants))
{
    Write-Error 'usage: android-bench.ps1 FIXTURES VARIANTS [ROUNDS] [REPS], or -Matrix FILE'
}
$pkg = 'io.github.vitasharp'
# the app's data folder (docs/android/README.md, "Storage"): the app's own answer (data-root.txt), checked
# against "All files access" (appops), by the phone-side command in build/android-data-root.txt
$dataRoot = ''
try
{
    $dataRoot = (adb shell (Get-Content -Raw (Join-Path $PSScriptRoot '..\tools\dev\android-data-root.txt')).Trim() 2>$null | Out-String).Trim()
}
catch
{
    $dataRoot = ''
}
if (-not $dataRoot)
{
    $dataRoot = '/sdcard/Android/data/io.github.vitasharp/files'
}
$remote = "$dataRoot/bench"
# the phone's screen is kept on until the end (build/android-awake.ps1); a watchdog that was already running stays on
& "$PSScriptRoot\android-awake.ps1" begin
$awakeOwned = $LASTEXITCODE -eq 0
$run = Get-Date -Format 'yyyyMMdd_HHmmss'
$here = Split-Path -Parent $PSScriptRoot
if ($Matrix)
{
    # matrix mode: the app runs the whole matrix by itself (Developer/BenchActivity.cs); this waits for its .done file
    $name = [System.IO.Path]::GetFileNameWithoutExtension($Matrix)
    $remoteResults = "$remote/matrix/results"
    if ((adb shell pidof "${pkg}:game") -ne $null)
    {
        Write-Error 'a game is running on the phone: not starting the matrix'
    }
    adb shell mkdir -p $remoteResults | Out-Null
    adb push $Matrix "$remote/matrix/$name.txt" | Out-Null
    adb shell am start -n "$pkg/$pkg.BenchActivity" --es matrix "${name}:$run" | Out-Null
    Write-Host "matrix $name started (run $run); touch $remoteResults/${name}_$run/STOP on the phone to end it early"
    $waited = 0
    while (-not (adb shell ls "$remoteResults/${name}_$run.done" 2>$null))
    {
        if ((adb shell pidof "${pkg}:bench") -eq $null)
        {
            Write-Host 'the matrix runner ended without a result:'
            adb shell cat "$remoteResults/errors.txt" 2>$null | Select-Object -Last 5
            if ($awakeOwned)
            {
                & "$PSScriptRootndroid-awake.ps1" stop
            }
            exit 1
        }
        Start-Sleep -Seconds 10
        $waited += 10
        if ($waited % 60 -eq 0)
        {
            $done = @(adb shell cat "$remoteResults/${name}_$run.tsv" 2>$null | Where-Object { $_ -and -not $_.StartsWith('#') }).Count
            Write-Host "  $waited s: $done boots done"
        }
    }
    $local = Join-Path $BenchDir 'matrix/results'
    New-Item -ItemType Directory -Force $local | Out-Null
    adb pull "$remoteResults/${name}_$run.tsv" $local | Out-Null
    adb pull "$remoteResults/${name}_$run.txt" $local | Out-Null
    adb pull "$remoteResults/${name}_$run" $local 2>$null | Out-Null
    Get-Content (Join-Path $local "${name}_$run.txt")
    Write-Host "rows: $(Join-Path $local "${name}_$run.tsv") (screenshots in ${name}_$run/)"
    if ($awakeOwned)
    {
        & "$PSScriptRootndroid-awake.ps1" stop
    }
    exit 0
}
$fx = @($Fixtures.Split(',') | Where-Object { $_ })
$vs = @($Variants.Split(',') | Where-Object { $_ })


if ((adb shell pidof "${pkg}:game") -ne $null) { Write-Error 'a game is running on the phone: not starting the bench' }
adb shell mkdir -p "$remote/fixtures" "$remote/variants" "$remote/results" | Out-Null
foreach ($f in $fx) {
    $local = Join-Path $BenchDir "fixtures/$f.vsgd"
    $remoteSize = (adb shell stat -c %s "$remote/fixtures/$f.vsgd" 2>$null)
    if ("$((Get-Item $local).Length)" -ne "$remoteSize".Trim()) { adb push $local "$remote/fixtures/$f.vsgd" | Out-Null }
}
foreach ($v in $vs) {
    adb shell rm -rf "$remote/variants/$v" | Out-Null
    $dir = Join-Path $BenchDir "variants/$v"
    if (Test-Path $dir) { adb push $dir "$remote/variants/" | Out-Null }
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
for ($r = 0; $r -lt $Rounds; $r++) {
    $order = if ($r % 2 -eq 1) { $vs[($vs.Count - 1)..0] } else { $vs }
    foreach ($f in $fx) {
        foreach ($v in $order) {
            adb shell am start -W -n "$pkg/$pkg.BenchActivity" --es bench "'fixture=$f;variant=$v;reps=$Reps;run=$run;$Param'" | Out-Null
            for ($t = 0; $t -lt 240; $t++) {
                if ((adb shell pidof "${pkg}:bench") -eq $null) { break }
                Start-Sleep -Milliseconds 500
            }
            Write-Host ("round $r $f ${v}: {0:F0} s" -f $sw.Elapsed.TotalSeconds)
        }
    }
}
$results = Join-Path $BenchDir 'results'
New-Item -ItemType Directory -Force $results | Out-Null
$tsv = Join-Path $results "$run.tsv"
adb pull "$remote/results/$run.tsv" $tsv 2>$null | Out-Null
# stamps=1 runs: the per-op intervals (results/RUN.stamps.tsv)
adb pull "$remote/results/$run.stamps.tsv" (Join-Path $results "$run.stamps.tsv") 2>$null | Out-Null
# flicker runs (-Param mode=flicker): one row per run, and the flagged frames' pictures
$ftsv = Join-Path $results "$run.flicker.tsv"
adb pull "$remote/results/$run.flicker.tsv" $ftsv 2>$null | Out-Null
if (Test-Path $ftsv) {
    adb pull "$remote/results/${run}_flicker" $results 2>$null | Out-Null
    Write-Host 'fixture variant pace frames flagged fps frames-flagged'; Get-Content $ftsv
    if ($awakeOwned) {
        & "$PSScriptRoot\android-awake.ps1" stop
    }
    exit 0
}

adb shell cat "$remote/results/errors.txt" 2>$null | Select-Object -Last 5
Write-Host ("$Rounds rounds in {0:F0} s; results $tsv" -f $sw.Elapsed.TotalSeconds)
if ($Perf) { & $Perf bench table $tsv --base $vs[0] --scenes $Scenes }
else {
    # dotnet run does not take MSBuild's -m (it reached the tool as an argument): build first, then run the build
    $proj = Join-Path $here 'tools/VitaSharp.PerfTools'
    dotnet build $proj -c Release -p:VitaSharpDeveloper=true -p:UseSharedCompilation=false -m:2 -v q -nologo | Out-Null
    dotnet run --no-build --project $proj -c Release -p:VitaSharpDeveloper=true -- bench table $tsv --base $vs[0] --scenes $Scenes
}
if ($awakeOwned) {
    & "$PSScriptRoot\android-awake.ps1" stop
}
