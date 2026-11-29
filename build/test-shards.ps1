# Runs the test suite (tests/VitaSharp.Tests) as N shards in parallel, one test process per shard
# (VITASHARP_TEST_SHARD=i/N: the test classes whose hash of the full name modulo N is i), joins their results and
# fails when a shard fails, when a run was aborted, or when the shards do not add up to the whole suite. Each shard is
# a process of its own, with its own static state, so the serial "guest" collection becomes N queues. Same as
# build/test-shards.sh.
param(
    [int]$Shards = 2,
    [string]$Filter = 'Category!=Slow',
    [string]$Configuration = 'Release',
    [switch]$NoBuild,
    [string]$ResultsDirectory = '',
    [switch]$Help,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$DotnetTestArgs = @()
)
$ErrorActionPreference = 'Stop'

if ($Help)
{
    'Usage: build/test-shards.ps1 [-Shards N] [-Filter F] [-Configuration C] [-NoBuild] [-ResultsDirectory D] [-Help]'
    '                             [-- <dotnet test arguments>]'
    '  Runs tests/VitaSharp.Tests as N shards in parallel (default 2), each in its own test process'
    '  (VITASHARP_TEST_SHARD=i/N), and joins the results. Fails when a shard fails, when a run was aborted (test host'
    '  crash), when a shard has no summary, when the shards'' listings (dotnet test --list-tests) do not add up to the'
    '  listing of the whole suite, or when a shard ran fewer tests than it lists.'
    '  -Shards N             number of shards (default 2; 1 = the whole suite in one process)'
    '  -Filter F             dotnet test filter (default "Category!=Slow")'
    '  -Configuration C      build configuration (default Release)'
    '  -NoBuild              run the tests already built (default: build the test project first, -m:2)'
    '  -ResultsDirectory D   folder for the shards'' logs and .trx files (default: a new temporary folder, kept)'
    '  Arguments after -- go to every dotnet test run (e.g. -- --blame-hang --blame-hang-timeout 10m).'
    exit 0
}

$testProject = 'tests/VitaSharp.Tests'

function Fail([string]$message)
{
    Write-Host "test-shards: $message"
    exit 1
}

# Counts the tests dotnet test --list-tests prints for one shard ('' = the whole suite).
function Get-ListCount([string]$shard)
{
    $env:VITASHARP_TEST_SHARD = $shard
    $listing = @(& dotnet test $testProject -c $Configuration --no-build --list-tests --filter $Filter)
    $code = $LASTEXITCODE
    Remove-Item Env:VITASHARP_TEST_SHARD -ErrorAction SilentlyContinue
    if ($code -ne 0)
    {
        if ($shard -eq '')
        {
            Fail 'dotnet test --list-tests failed'
        }

        Fail "shard ${shard}: dotnet test --list-tests failed"
    }

    return @($listing | Where-Object { $_ -match '^    \S' }).Count
}

# One field (Failed, Passed, Skipped, Total) of the last summary line of a dotnet test log; -1 without a summary.
function Get-SummaryField([string]$log, [string]$field)
{
    $summary = @(Select-String -Path $log -Pattern "^(Passed|Failed)!.*[ ,]${field}: *([0-9]+)")
    if ($summary.Count -eq 0)
    {
        return -1
    }

    return [int]$summary[-1].Matches[0].Groups[2].Value
}

if ($Shards -lt 1)
{
    Fail "-Shards must be a positive number: $Shards"
}

# English output from dotnet: the summaries and the abort message are read from it; no crash dumps
$env:DOTNET_CLI_UI_LANGUAGE = 'en'
$env:DOTNET_DbgEnableMiniDump = '0'
if ($ResultsDirectory -eq '')
{
    $ResultsDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('test-shards-' + [guid]::NewGuid().ToString('N'))
}

New-Item -ItemType Directory -Force -Path $ResultsDirectory | Out-Null
$ResultsDirectory = (Resolve-Path $ResultsDirectory).Path
Set-Location (Join-Path $PSScriptRoot '..')

if (-not $NoBuild)
{
    'test-shards: build of the tests'
    $buildLog = Join-Path $ResultsDirectory 'build.log'
    & dotnet build $testProject -c $Configuration -m:2 -p:UseSharedCompilation=false -nologo -v q *> $buildLog
    if ($LASTEXITCODE -ne 0)
    {
        Get-Content $buildLog -Tail 30
        Fail 'build of the tests'
    }
}

$whole = Get-ListCount ''
$listed = @()
for ($i = 0; $i -lt $Shards; $i++)
{
    $listed += Get-ListCount "$i/$Shards"
}

$listedSum = ($listed | Measure-Object -Sum).Sum
if ($listedSum -ne $whole)
{
    Fail "the shards list $listedSum tests, the whole suite $whole"
}

"test-shards: $Shards shards, $whole tests listed ($($listed -join ' '))"

# each shard in its own process, its output into its own log (dotnet resolved from the PATH like the runs above)
$dotnet = (Get-Command dotnet).Source
$processes = @()
for ($i = 0; $i -lt $Shards; $i++)
{
    $arguments = @('test', $testProject, '-c', $Configuration, '--no-build', '--filter', "`"$Filter`"",
        '--results-directory', "`"$(Join-Path $ResultsDirectory "shard-$i")`"", '--logger', "`"trx;LogFileName=shard-$i.trx`"")
    foreach ($argument in $DotnetTestArgs)
    {
        $arguments += "`"$argument`""
    }

    $env:VITASHARP_TEST_SHARD = "$i/$Shards"
    $log = Join-Path $ResultsDirectory "shard-$i.log"
    $process = Start-Process -FilePath $dotnet -ArgumentList $arguments -NoNewWindow -PassThru `
        -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    # the handle kept open now: without it, ExitCode is empty once the process has ended (Windows PowerShell)
    $null = $process.Handle
    $processes += $process
}

Remove-Item Env:VITASHARP_TEST_SHARD -ErrorAction SilentlyContinue
$failures = 0
$totalSum = 0
$passedSum = 0
$failedSum = 0
$skippedSum = 0
for ($i = 0; $i -lt $Shards; $i++)
{
    $process = $processes[$i]
    $process.WaitForExit()
    $code = $process.ExitCode
    $log = Join-Path $ResultsDirectory "shard-$i.log"
    # stderr (the abort message) joins the log, as the .sh script's 2>&1 does
    Get-Content "$log.err" | Add-Content $log
    Remove-Item "$log.err"
    $summary = @(Select-String -Path $log -Pattern '^(Passed|Failed)!' | ForEach-Object { $_.Line })
    $last = if ($summary.Count -gt 0) { $summary[-1] } else { '' }
    "test-shards: shard $i/${Shards}: exit $code, $last"
    if ($code -ne 0)
    {
        Select-String -Path $log -Pattern '^\s+Failed |\[FAIL\]' | Select-Object -First 20 | ForEach-Object { $_.Line }
        "test-shards: shard $i/${Shards}: dotnet test exited with $code"
        $failures++
    }

    if (Select-String -Path $log -Pattern 'Test Run Aborted|Test host process crashed|test run was aborted' -Quiet)
    {
        "test-shards: shard $i/${Shards}: the test run was aborted (test host crash): not every test ran"
        $failures++
    }

    $total = Get-SummaryField $log 'Total'
    if ($total -lt 0)
    {
        "test-shards: shard $i/${Shards}: no test summary in the output of dotnet test"
        $failures++
        continue
    }

    if ($total -lt $listed[$i])
    {
        "test-shards: shard $i/${Shards}: $total tests ran, $($listed[$i]) listed"
        $failures++
    }

    $totalSum += $total
    $passedSum += Get-SummaryField $log 'Passed'
    $failedSum += Get-SummaryField $log 'Failed'
    $skippedSum += Get-SummaryField $log 'Skipped'
}

"test-shards: total $totalSum (passed $passedSum, failed $failedSum, skipped $skippedSum), $whole listed; logs in $ResultsDirectory"
if ($failures -gt 0)
{
    Fail "$failures problem(s) in the shards"
}

'test-shards: ok'
