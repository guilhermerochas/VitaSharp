# Compares a test game run (tests/VitaSharp.TestGame results.txt) with a recording made on a real PS Vita: the
# console's own results are the expected ones (the pspautotests model), so a divergence is an emulator bug, or a check
# whose assumption the console refutes. Same as build/testgame-compare.sh.
# Usage: build/testgame-compare.ps1 <results.txt> <recording.txt>
#        build/testgame-compare.ps1 -Record <console results.txt> <recording.txt> [volatile.txt]
#   compare: a line is compared when both sides have it; the status when both are OK or FAIL (SKIP on either side is
#            not compared), the value too unless the recording has <*> there (<uid> stands for any 8-digit hex
#            number). A line recorded on the console but missing from the run is a divergence; a check the
#            recording does not have (newer than it) is only counted. Exit 0 = no divergence, 1 = divergences.
#   -Record: writes a recording from the results.txt a console wrote (ux0:data/VSTEST/results.txt of a complete
#            run): the values that depend on the moment, the host or the console's settings (volatile.txt, by
#            default tests/VitaSharp.TestGame/expected/volatile.txt) become <*>, or get <uid> for kernel object IDs.
# The recordings live in tests/VitaSharp.TestGame/expected/vita-<firmware>.txt; build/testgame-run.ps1 compares a run
# with each of them. Requirements: Windows PowerShell 5.1 or PowerShell 7 (Windows, Linux, macOS).
param(
    [Parameter(Position = 0)][string]$First,
    [Parameter(Position = 1)][string]$Second,
    [Parameter(Position = 2)][string]$Volatile,
    [switch]$Record,
    [switch]$Help
)
$ErrorActionPreference = 'Stop'
$hexPattern = '0x[0-9A-Fa-f]{8}'

function Show-Usage {
    Get-Content $PSCommandPath -TotalCount 14 | ForEach-Object { $_ -replace '^# ?', '' }
}

function ConvertTo-GlobRegex([string]$glob) {
    # No limit: -split keeps the empty parts in both editions, and a negative limit means "split from the right, at
    # most N parts" in PowerShell 7 (pwsh on Linux and macOS) but "no limit" in Windows PowerShell 5.1.
    $parts = $glob -split '\*' | ForEach-Object { [regex]::Escape($_) }
    return '^' + ($parts -join '.*') + '$'
}

function ConvertTo-ValueRegex([string]$value) {
    $builder = New-Object System.Text.StringBuilder
    $index = 0
    while ($index -lt $value.Length) {
        if ($value.Substring($index).StartsWith('<uid>')) {
            [void]$builder.Append($hexPattern)
            $index += 5
        }
        elseif ($value.Substring($index).StartsWith('<*>')) {
            [void]$builder.Append('.*')
            $index += 3
        }
        else {
            [void]$builder.Append([regex]::Escape($value.Substring($index, 1)))
            $index += 1
        }
    }
    return '^' + $builder.ToString() + '$'
}

function Hide-Uids([string]$value) {
    return [regex]::Replace($value, $hexPattern, {
            param($match)
            $token = $match.Value
            if ('01234567'.Contains($token.Substring(2, 1)) -and $token -ne '0x00000000') {
                return '<uid>'
            }
            return $token
        })
}

function Read-Lines([string]$path) {
    return @(Get-Content -LiteralPath $path | ForEach-Object { $_.TrimEnd("`r") })
}

function Write-Recording([string]$source, [string]$recording, [string]$volatilePath) {
    $lines = Read-Lines $source
    if (@($lines | Where-Object { $_ -match '^# done' }).Count -eq 0) {
        [Console]::Error.WriteLine("testgame-compare: $source is not a complete run (no '# done' line)")
        exit 2
    }
    if (-not (Test-Path -LiteralPath $volatilePath -PathType Leaf)) {
        [Console]::Error.WriteLine("testgame-compare: no volatile rules at $volatilePath")
        exit 2
    }
    $rules = @()
    foreach ($line in (Read-Lines $volatilePath)) {
        if ($line -match '^#' -or $line -eq '') {
            continue
        }
        $fields = $line -split "`t"
        $rules += , @($fields[0], (ConvertTo-GlobRegex $fields[1]), $fields[2])
    }
    $output = New-Object System.Collections.Generic.List[string]
    $output.Add("# VitaSharp test game recording from a real PS Vita (build/testgame-compare.sh --record): area`tcheck`tstatus`tvalue")
    $output.Add('# <*> = any value, <uid> = any 8-digit hex number (a kernel object ID)')
    $checks = 0
    foreach ($line in $lines) {
        if ($line -match '^# firmware ') {
            $output.Add($line)
            continue
        }
        if ($line -match '^#') {
            continue
        }
        $fields = $line -split "`t", 4
        if ($fields.Count -lt 3) {
            continue
        }
        $value = ''
        if ($fields.Count -eq 4) {
            $value = $fields[3]
        }
        foreach ($rule in $rules) {
            if ($fields[0] -ceq $rule[0] -and $fields[1] -cmatch $rule[1]) {
                if ($rule[2] -eq 'uid') {
                    $value = Hide-Uids $value
                }
                else {
                    $value = '<*>'
                }
                break
            }
        }
        $output.Add("$($fields[0])`t$($fields[1])`t$($fields[2])`t$value")
        $checks++
    }
    $text = ($output -join "`n") + "`n"
    [IO.File]::WriteAllText([IO.Path]::GetFullPath($recording), $text, (New-Object System.Text.UTF8Encoding $false))
    Write-Host "testgame-compare: wrote $recording ($checks checks)"
}

function Test-Decided([string]$status) {
    return $status -eq 'OK' -or $status -eq 'FAIL'
}

function Compare-Run([string]$results, [string]$recording) {
    $expectedStatus = New-Object System.Collections.Hashtable ([StringComparer]::Ordinal)
    $expectedValue = New-Object System.Collections.Hashtable ([StringComparer]::Ordinal)
    $order = New-Object System.Collections.Generic.List[string]
    $consoleFirmware = 'unknown'
    foreach ($line in (Read-Lines $recording)) {
        if ($line -match '^# firmware ') {
            $consoleFirmware = $line.Substring(11)
            continue
        }
        if ($line -match '^#' -or $line -eq '') {
            continue
        }
        $fields = $line -split "`t", 4
        $key = "$($fields[0])`t$($fields[1])"
        if (-not $expectedStatus.ContainsKey($key)) {
            $order.Add($key)
        }
        $expectedStatus[$key] = $fields[2]
        $expectedValue[$key] = ''
        if ($fields.Count -eq 4) {
            $expectedValue[$key] = $fields[3]
        }
    }
    $runFirmware = 'unknown'
    $seen = New-Object System.Collections.Hashtable ([StringComparer]::Ordinal)
    $compared = 0
    $diverged = 0
    $missing = 0
    $notCompared = 0
    $notRecorded = 0
    foreach ($line in (Read-Lines $results)) {
        if ($line -match '^# firmware ') {
            $runFirmware = $line.Substring(11)
            continue
        }
        if ($line -match '^#') {
            continue
        }
        $fields = $line -split "`t", 4
        if ($fields.Count -lt 3) {
            continue
        }
        $value = ''
        if ($fields.Count -eq 4) {
            $value = $fields[3]
        }
        $key = "$($fields[0])`t$($fields[1])"
        $seen[$key] = $true
        if (-not $expectedStatus.ContainsKey($key)) {
            $notRecorded++
            continue
        }
        if (-not (Test-Decided $expectedStatus[$key]) -or -not (Test-Decided $fields[2])) {
            $notCompared++
            continue
        }
        $compared++
        if ($expectedStatus[$key] -cne $fields[2]) {
            Write-Host "testgame-compare: DIVERGE $($fields[0]) $($fields[1]): status on the console $($expectedStatus[$key]), here $($fields[2]) (console `"$($expectedValue[$key])`", here `"$value`")"
            $diverged++
            continue
        }
        if ($expectedValue[$key] -eq '<*>') {
            continue
        }
        if ($value -cnotmatch (ConvertTo-ValueRegex $expectedValue[$key])) {
            Write-Host "testgame-compare: DIVERGE $($fields[0]) $($fields[1]): value on the console `"$($expectedValue[$key])`", here `"$value`""
            $diverged++
        }
    }
    foreach ($key in $order) {
        if (-not $seen.ContainsKey($key)) {
            $parts = $key -split "`t"
            Write-Host "testgame-compare: MISSING $($parts[0]) $($parts[1]): recorded on the console, not in this run"
            $missing++
        }
    }
    $name = Split-Path -Leaf $recording
    Write-Host "testgame-compare: $name (console firmware $consoleFirmware, this run $runFirmware): $compared compared, $diverged diverged, $missing missing, $notCompared not compared (SKIP), $notRecorded not recorded"
    if ($diverged + $missing -gt 0) {
        Write-Host "testgame-compare: $($diverged + $missing) divergences from the console"
        exit 1
    }
    Write-Host 'testgame-compare: ok'
    exit 0
}

if ($Help) {
    Show-Usage
    exit 0
}
if ($Record) {
    if (-not $First -or -not $Second) {
        Show-Usage
        exit 2
    }
    if (-not (Test-Path -LiteralPath $First -PathType Leaf)) {
        [Console]::Error.WriteLine("testgame-compare: no results at $First")
        exit 2
    }
    if (-not $Volatile) {
        $Volatile = Join-Path $PSScriptRoot '../tests/VitaSharp.TestGame/expected/volatile.txt'
    }
    Write-Recording $First $Second $Volatile
    exit 0
}
if (-not $First -or -not $Second) {
    Show-Usage
    exit 2
}
foreach ($file in @($First, $Second)) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
        [Console]::Error.WriteLine("testgame-compare: no file at $file")
        exit 2
    }
}
Compare-Run $First $Second
