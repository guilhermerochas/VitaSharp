# Code coverage of the test suite: runs tests/VitaSharp.Tests (Category!=Slow, without the Timing tests that the
# instrumentation slows below their floors) with the coverlet collector and turns the Cobertura output into an HTML
# report plus Markdown/text summaries with ReportGenerator.
# Usage: build/coverage.ps1 [output folder] [--merge=<folder>] [--gate]   (same as build/coverage.sh)
#   output folder: where the raw results and the report go; default a temp folder (report in <out>\report).
#   One part of the suite: with VITASHARP_TEST_SHARD=i/n the run also leaves <out>\parts\coverage-part-i-of-n.cobertura.xml
#   and .txt (its tests and assemblies). --merge=<folder> runs no test: it adds up the parts in the folder and makes the
#   report of the whole suite. It fails with exit 5 unless parts 0 to n-1 are all there, each with tests and assemblies.
#   An empty measurement (Summary.txt with "Assemblies: 0") fails with exit 4, gate or not.
#   --gate: fail (exit 3) when the overall line coverage or an assembly's is below its minimum in build/coverage-gate.txt
#           (the CI coverage job). Raise the minimums when a measurement passes them; never lower them.
#   env: REPORTGENERATOR (a reportgenerator executable to use; otherwise installed with --tool-path under <out>\tools).
# Measured: the src projects the test project references (Core, Gxm.Shader, Mobile.Core, Renderer.Vulkan, Desktop), without the
# code third-party source generators write (System.Text.Json, LibraryImport). Android needs its workload and is not
# built by the tests, so it is not in the report. The renderer's tests need a software Vulkan device
# (Windows: Mesa lavapipe in %LOCALAPPDATA%\VitaSharpTools\mesa, else SwiftShader from Edge/Chrome;
# Linux: Mesa lavapipe; macOS: MoltenVK) and are skipped without one (tests/VitaSharp.Tests/SoftwareVulkan.cs).
# 'Continue': Windows PowerShell 5.1 turns a native command's stderr lines into errors when the output is redirected
$ErrorActionPreference = 'Continue'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ($args -contains '--help' -or $args -contains '-h') {
    Get-Content $PSCommandPath -TotalCount 17 | ForEach-Object { $_ -replace '^# ?', '' }
    exit 0
}
$gate = $args -contains '--gate'
$merge = $null
$positional = @()
foreach ($argument in $args) {
    if ($argument -match '^--merge=(.+)$') {
        $merge = $Matches[1]
    }
    elseif ($argument -match '^--merge=?$') {
        [Console]::Error.WriteLine('coverage: --merge needs a folder: --merge=<folder>')
        exit 2
    }
    elseif ($argument -ne '--gate') {
        $positional += $argument
    }
}
$out = if ($positional.Count -gt 0) { $positional[0] } else { Join-Path ([IO.Path]::GetTempPath()) 'vitasharp-coverage' }
New-Item -ItemType Directory -Force $out | Out-Null
$out = (Resolve-Path $out).Path
$results = Join-Path $out 'results'
$shard = $env:VITASHARP_TEST_SHARD

# The number of a "name=number" line of a part's .txt (0 when it is not there).
function Get-PartValue([string] $File, [string] $Name) {
    foreach ($line in Get-Content $File) {
        if ($line -match "^$Name=([0-9]+)") { return [int]$Matches[1] }
    }
    return 0
}

function Stop-Parts([string] $Message) {
    [Console]::Error.WriteLine($Message)
    exit 5
}

# Keeps what the merge needs of one part of the suite: the raw coverage and the numbers of tests and assemblies.
function Save-Part([int] $Assemblies) {
    $index, $count = $shard -split '/'
    $name = "coverage-part-$index-of-$count"
    $raw = @(Get-ChildItem $results -Recurse -Filter 'coverage.cobertura.xml' | ForEach-Object FullName)
    # the trx logger leaves a copy of the file under <run>\In\<machine>: the same bytes are the same measurement
    $distinct = @($raw | ForEach-Object { [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes($_))) } | Sort-Object -Unique)
    if ($distinct.Count -ne 1) { Stop-Parts "coverage part ${shard}: expected one coverage.cobertura.xml, found: $raw" }
    $trx = Join-Path $results 'coverage.trx'
    $total = 0
    $failed = 0
    if (Test-Path $trx) {
        $counters = Select-String -Path $trx -Pattern '<Counters total="([0-9]+)".* failed="([0-9]+)"' | Select-Object -First 1
        if ($counters) {
            $total = [int]$counters.Matches[0].Groups[1].Value
            $failed = [int]$counters.Matches[0].Groups[2].Value
        }
    }
    if ($total -eq 0) { Stop-Parts "coverage part ${shard}: no test ran ($trx)" }
    $parts = Join-Path $out 'parts'
    if (Test-Path $parts) { Remove-Item -Recurse -Force $parts }
    New-Item -ItemType Directory -Force $parts | Out-Null
    Copy-Item $raw[0] (Join-Path $parts "$name.cobertura.xml")
    Set-Content -Encoding ascii -Path (Join-Path $parts "$name.txt") -Value "tests=$total", "failed=$failed", "assemblies=$Assemblies"
    "coverage part ${shard}: $total tests, $Assemblies assemblies"
}

$reports = $null
$testExit = 0
if ($merge) {
    # every part of one division of the suite must be there
    $count = $null
    foreach ($file in Get-ChildItem $merge -Filter 'coverage-part-*' -ErrorAction SilentlyContinue) {
        if ($file.Name -notmatch '^coverage-part-(0|[1-9][0-9]*)-of-([1-9][0-9]*)\.(cobertura\.xml|txt)$') {
            Stop-Parts "coverage merge: unexpected file $($file.Name) in $merge"
        }
        if (($null -ne $count -and $count -ne [int]$Matches[2]) -or [int]$Matches[1] -ge [int]$Matches[2]) {
            Stop-Parts "coverage merge: $($file.Name) belongs to another division of the suite"
        }
        $count = [int]$Matches[2]
    }
    if ($null -eq $count) { Stop-Parts "coverage merge: no parts in $merge" }
    $tests = @()
    $failed = 0
    $raw = @()
    for ($i = 0; $i -lt $count; $i++) {
        $file = Join-Path $merge "coverage-part-$i-of-$count"
        foreach ($needed in "$file.cobertura.xml", "$file.txt") {
            if (-not (Test-Path $needed) -or (Get-Item $needed).Length -eq 0) { Stop-Parts "coverage merge: part $i/$count is missing" }
        }
        if ((Get-PartValue "$file.txt" 'tests') -eq 0 -or (Get-PartValue "$file.txt" 'assemblies') -eq 0) {
            Stop-Parts "coverage merge: part $i/$count has no tests or no assemblies"
        }
        $tests += Get-PartValue "$file.txt" 'tests'
        $failed += Get-PartValue "$file.txt" 'failed'
        $raw += "$file.cobertura.xml"
    }
    $sum = ($tests | Measure-Object -Sum).Sum
    $line = "Tests: $sum ($($tests -join ' + ')), failed $failed"
    Set-Content -Encoding ascii -Path (Join-Path $out 'tests.txt') -Value $line
    $line
    $reports = $raw -join ';'
}
else {
    if (Test-Path $results) { Remove-Item -Recurse -Force $results }

    # Release maps the repository folder to /_/ in the PDBs (Directory.Build.targets) and coverlet drops every module whose
    # sources it cannot find ("Assemblies: 0"), so this build keeps the real paths: an empty global PathMap wins over the one
    # of the targets file. PdbPathTests, which reads the PDB paths of the build, is skipped by this variable.
    $env:VITASHARP_COVERAGE = '1'
    dotnet test (Join-Path $root 'tests/VitaSharp.Tests') -c Release --filter 'Category!=Slow&Category!=Timing' -m:2 `
        -p:UseSharedCompilation=false "-p:PathMap=" -nr:false --disable-build-servers --blame-hang-timeout 10m `
        --collect:'XPlat Code Coverage' --logger 'trx;LogFileName=coverage.trx' --results-directory $results `
        -- RunConfiguration.MaxCpuCount=2 `
        'DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=cobertura' `
        'DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include=[VitaSharp.*]*' `
        'DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Exclude=[VitaSharp.Tests]*' `
        'DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.ExcludeByFile=**/System.Text.Json.SourceGeneration/**/*.cs,**/Microsoft.Interop.LibraryImportGenerator/**/*.cs'
    $testExit = $LASTEXITCODE
}

$rg = $env:REPORTGENERATOR
if (-not $rg) {
    $tools = Join-Path $out 'tools'
    $rg = Join-Path $tools 'reportgenerator.exe'
    if (-not (Test-Path $rg)) { dotnet tool install dotnet-reportgenerator-globaltool --tool-path $tools | Out-Null }
}
if (-not $merge) {
    $reports = (Get-ChildItem $results -Recurse -Filter 'coverage.cobertura.xml' | ForEach-Object FullName) -join ';'
}
if (-not $reports) { Write-Error "no coverage.cobertura.xml under $results" }
& $rg "-reports:$reports" "-targetdir:$(Join-Path $out 'report')" '-reporttypes:Html;MarkdownSummary;TextSummary'
$summary = Join-Path $out 'report/Summary.txt'
Get-Content $summary -TotalCount 20
Get-Content $summary | Where-Object { $_ -match '^VitaSharp\.\S+\s+[0-9.]+%$' }
$assemblies = $null
foreach ($line in Get-Content $summary) {
    if ($line -match '^\s*Assemblies:\s*([0-9]+)') { $assemblies = [int]$Matches[1]; break }
}
if ($null -eq $assemblies -or $assemblies -eq 0) {
    [Console]::Error.WriteLine("coverage is EMPTY: $summary reports no assemblies (coverlet found no sources); the measurement is not valid")
    exit 4
}
if (-not $merge -and $shard) { Save-Part $assemblies }
if ($testExit -ne 0) { "tests failed (exit $testExit); the report covers the tests that ran"; exit $testExit }

if ($gate) {
    # measured values: "Line coverage: 60.1%" and the assembly lines "VitaSharp.Core   66.1%"
    $measured = @{}
    foreach ($line in Get-Content $summary) {
        if ($line -match '^\s*Line coverage:\s*([0-9.]+)%') { $measured['Overall'] = [double]$Matches[1] }
        elseif ($line -match '^(VitaSharp\.\S+)\s+([0-9.]+)%$') { $measured[$Matches[1]] = [double]$Matches[2] }
    }
    $failed = 0
    foreach ($line in Get-Content (Join-Path $root 'build/coverage-gate.txt')) {
        if ($line -match '^\s*(#|$)') { continue }
        $name, $min = -split $line
        $min = [double]::Parse($min, [Globalization.CultureInfo]::InvariantCulture)
        if (-not $measured.ContainsKey($name)) { "coverage gate: $name was not measured"; $failed = 1; continue }
        $value = $measured[$name]
        if ($value -lt $min) { "coverage gate: $name $value% is below its minimum $min%"; $failed = 1 }
        elseif ($value -ge $min + 1) { "coverage gate: $name $value% (minimum $min%: raise it in build/coverage-gate.txt)" }
        else { "coverage gate: $name $value% (minimum $min%)" }
    }
    if ($failed) { exit 3 }
}
