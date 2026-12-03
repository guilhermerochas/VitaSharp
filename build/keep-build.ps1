# Keeps this checkout's desktop executable by commit, outside the repository, so a bisection only boots builds.
# Same as build/keep-build.sh. Requirements, layout and use: docs/notes/kept-builds.md.
param(
    [string]$Rid = '',
    [int]$Keep = 20,
    [string]$Store = '',
    [switch]$Force,
    [switch]$Help,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$PublishArgs = @()
)
$ErrorActionPreference = 'Stop'

if ($Help)
{
    'Usage: build/keep-build.ps1 [-Rid <rid>] [-Keep <n>] [-Store <folder>] [-Force] [-- <dotnet publish args>]'
    '  Publishes src/VitaSharp.Desktop self-contained, single file, Release, for <rid> (default: this host''s) into'
    '  <store>/<full commit hash>/ with a build.txt (commit, rid, UTC time, subject), adds the commit to'
    '  <store>/kept.txt and removes the oldest kept builds past <n> (default 20). <store>: -Store, else'
    '  $env:VITASHARP_KEPT_BUILDS, else VitaSharp/kept-builds in the local application data folder (Windows'
    '  %LOCALAPPDATA%, Linux $XDG_DATA_HOME or ~/.local/share, macOS ~/Library/Application Support): the folder the'
    '  emulator''s STALL line looks in (Core.Util.KeptBuilds). A commit already kept is skipped unless -Force. The work'
    '  tree must have no changes to tracked files: a kept build is exactly its commit. Run it after each merge on main.'
    exit 0
}

$index = 'kept.txt'

function Stop-KeepBuild([string]$message)
{
    [Console]::Error.WriteLine("keep-build: $message")
    exit 1
}

function Get-HostRid
{
    $architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    if ($architecture -ne 'x64' -and $architecture -ne 'arm64')
    {
        Stop-KeepBuild "unknown architecture ${architecture}: pass -Rid"
    }

    # $IsLinux and $IsMacOS exist only in PowerShell 6+; Windows PowerShell 5.1 runs only on Windows
    if (Get-Variable -Name IsLinux -ErrorAction SilentlyContinue)
    {
        if ($IsLinux)
        {
            return "linux-$architecture"
        }

        if ($IsMacOS)
        {
            return "osx-$architecture"
        }
    }

    return "win-$architecture"
}

function Get-DefaultStore
{
    if ($env:VITASHARP_KEPT_BUILDS)
    {
        return $env:VITASHARP_KEPT_BUILDS
    }

    # the folder .NET's Environment.SpecialFolder.LocalApplicationData names on each system (as Core.Util.KeptBuilds)
    $base = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    return (Join-Path (Join-Path $base 'VitaSharp') 'kept-builds')
}

function Get-IndexLines([string]$path)
{
    if (-not (Test-Path -LiteralPath $path))
    {
        return @()
    }

    return @(Get-Content -LiteralPath $path | Where-Object { $_ -ne '' })
}

function Set-IndexLines([string]$path, [string[]]$lines)
{
    # LF, no BOM: the same file as the .sh writes
    $text = ''
    foreach ($line in $lines)
    {
        $text += $line + "`n"
    }

    [System.IO.File]::WriteAllText($path, $text)
}

if ($PublishArgs.Count -gt 0 -and $PublishArgs[0] -eq '--')
{
    $PublishArgs = @($PublishArgs | Select-Object -Skip 1)
}

if ($Keep -lt 1)
{
    Stop-KeepBuild '-Keep must be a number of at least 1'
}

if (-not $Rid)
{
    $Rid = Get-HostRid
}

if (-not $Store)
{
    $Store = Get-DefaultStore
}

# a relative -Store is the caller's folder, not the repository's
$Store = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Store)
Set-Location (Join-Path $PSScriptRoot '..')
$commit = (git rev-parse HEAD)
if ($LASTEXITCODE -ne 0 -or -not $commit)
{
    Stop-KeepBuild "not a git checkout: $(Get-Location)"
}

$commit = $commit.Trim()
$changes = (git status --porcelain --untracked-files=no)
if ($changes)
{
    Stop-KeepBuild 'the work tree has changes to tracked files: commit or discard them (a kept build is exactly its commit)'
}

$target = Join-Path $Store $commit
if ((Test-Path -LiteralPath (Join-Path $target 'build.txt')) -and -not $Force)
{
    "keep-build: $commit is already kept in $target"
    exit 0
}

New-Item -ItemType Directory -Force -Path $Store | Out-Null
$partial = Join-Path $Store "$commit.partial"
if (Test-Path -LiteralPath $partial)
{
    Remove-Item -LiteralPath $partial -Recurse -Force
}

"keep-build: publishing $commit for $Rid"
& dotnet publish 'src/VitaSharp.Desktop/VitaSharp.Desktop.csproj' -c Release -r $Rid --self-contained true -p:PublishSingleFile=true -o $partial @PublishArgs
if ($LASTEXITCODE -ne 0)
{
    if (Test-Path -LiteralPath $partial)
    {
        Remove-Item -LiteralPath $partial -Recurse -Force
    }

    Stop-KeepBuild 'dotnet publish failed: nothing kept'
}

$utc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
$subject = (git log -1 --format=%s)
Set-IndexLines (Join-Path $partial 'build.txt') @("commit=$commit", "rid=$Rid", "utc=$utc", "subject=$subject")
if (Test-Path -LiteralPath $target)
{
    Remove-Item -LiteralPath $target -Recurse -Force
}

Move-Item -LiteralPath $partial -Destination $target

$indexPath = Join-Path $Store $index
$lines = @(Get-IndexLines $indexPath | Where-Object { -not $_.StartsWith("$commit ") })
$lines += "$commit $utc $Rid"
while ($lines.Count -gt $Keep)
{
    $old = ($lines[0] -split ' ')[0]
    if ($old -match '^[0-9a-f]{40}$')
    {
        $oldPath = Join-Path $Store $old
        if (Test-Path -LiteralPath $oldPath)
        {
            Remove-Item -LiteralPath $oldPath -Recurse -Force
        }

        "keep-build: removed $old"
    }

    $lines = @($lines | Select-Object -Skip 1)
}

Set-IndexLines $indexPath $lines
"keep-build: kept $commit in $target"
