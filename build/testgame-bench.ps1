# Bench of a drawing thread's load on the PC (tests/VitaSharp.TestGame area "bench", docs/notes/testgame-bench.md):
# runs only the test game's bench area headless with --phone-profile (two host cores, VITASHARP_PHONE_AFFINITY), for
# N frames, and prints the drawing thread's frame: guest code x HLE x waits (PERF cycles), HLE calls per frame and the
# top functions, uniform KB per frame and the GC. A/B: two builds (--b=) or one build with another environment
# (--env-b=), runs alternated A B A B, medians. No game data and no phone: the load is synthetic.
# Usage: build/testgame-bench.ps1 --a=<VitaSharp.Desktop executable or .dll> --vpk=<VitaSharpTest.vpk> [options]
#   (the same options as build/testgame-bench.sh, which this script runs through bash: Git for Windows' bash on
#   Windows, the system's bash elsewhere; the log parsing is one awk file, build/testgame-bench.awk, for both)
#   --b=<executable or .dll>  second build (A/B); --env-a=K=V / --env-b=K=V (repeatable): environment of one side
#   --runs=N --frames=N --warmup=N --present=N --bench=TEXT --affinity=MASK --thread=NAME --phone-log=FILE
#   --phone-thread=NAME --out=DIR --seconds=N   (build/testgame-bench.sh --help says what each does)
# Run it in a heavy-job slot when other work shares the PC: the numbers depend on the host's load.
$ErrorActionPreference = 'Stop'

if ($args.Count -eq 0 -or $args -contains '-h' -or $args -contains '--help' -or $args -contains '-Help')
{
    Get-Content -Path $PSCommandPath | Where-Object { $_ -match '^#' } | ForEach-Object { $_ -replace '^# ?', '' }
    exit 0
}

$script = Join-Path $PSScriptRoot 'testgame-bench.sh'
$bash = $null
if ($IsWindows -or $env:OS -eq 'Windows_NT')
{
    # Git for Windows' bash (not WSL's bash.exe in System32: that one sees other paths and has no Windows programs)
    foreach ($candidate in @("$env:ProgramFiles\Git\bin\bash.exe", "${env:ProgramFiles(x86)}\Git\bin\bash.exe"))
    {
        if ($candidate -and (Test-Path $candidate))
        {
            $bash = $candidate
            break
        }
    }
    if (-not $bash)
    {
        $git = Get-Command git -ErrorAction SilentlyContinue
        if ($git)
        {
            $candidate = Join-Path (Split-Path (Split-Path $git.Source)) 'bin\bash.exe'
            if (Test-Path $candidate)
            {
                $bash = $candidate
            }
        }
    }
}
else
{
    $found = Get-Command bash -ErrorAction SilentlyContinue
    if ($found)
    {
        $bash = $found.Source
    }
}
if (-not $bash)
{
    Write-Error 'testgame-bench.ps1: no bash found (Windows: install Git for Windows; Linux/macOS: bash)'
    exit 2
}
& $bash $script @args
exit $LASTEXITCODE
