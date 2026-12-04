# Builds SQLite as a static library, which the libretro core has inside itself instead of e_sqlite3 next to it
# (build/Sqlite.targets), into third_party/sqlite/<version>/<RID>/ (not committed).
# The source is sqlite.org's, of the version in the SourceGear.sqlite3 package and with its options
# (build/sqlite-options.txt; SqliteBuildTests fails when the package changes). SHA-256 of sqlite3.c, whose SHA3-256 is the
# one published in https://sqlite.org/releaselog/3_50_4.html.
# Needs the MSVC build tools. Linux/macOS: build/build-sqlite.sh (same steps).
param([switch]$Help)
$ErrorActionPreference = 'Stop'
if ($Help) {
    Get-Content $PSCommandPath | Select-Object -First 6 | ForEach-Object { $_ -replace '^# ?', '' }
    exit 0
}

$version = '3.50.4'
$archive = 'sqlite-amalgamation-3500400'
$url = "https://sqlite.org/2025/$archive.zip"
$sourceHash = 'e3f5d6901e7492af4a1fc8c4d745cae84c264942524c3fbfc02b82a5ca8818c8'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$work = Join-Path $root 'third_party\sqlite\.download'
$out = Join-Path $root "third_party\sqlite\$version\win-x64"

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { throw 'The MSVC build tools were not found (Visual Studio Build Tools, "Desktop development with C++")' }
$env:PATH = "$(Split-Path $vswhere);$env:PATH" # vcvars64.bat calls it by name
$studio = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $studio) { throw 'Visual Studio has no C++ tools for x64' }
$environment = Join-Path $studio 'VC\Auxiliary\Build\vcvars64.bat'

if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory -Force $work | Out-Null
New-Item -ItemType Directory -Force $out | Out-Null
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$zip = Join-Path $work "$archive.zip"
Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip
Expand-Archive -Path $zip -DestinationPath $work
$source = Join-Path $work "$archive\sqlite3.c"
$hash = (Get-FileHash -Algorithm SHA256 $source).Hash
if ($hash -ne $sourceHash) { throw "sqlite3.c has SHA-256 $hash, not $sourceHash" }

# the static C runtime (/MT), as Native AOT links its own code
$options = Get-Content (Join-Path $PSScriptRoot 'sqlite-options.txt') | Where-Object { $_ } | ForEach-Object { "/D$_" }
$compile = "cl /nologo /c /O2 /MT $($options -join ' ') /Fo`"$work\sqlite3.obj`" `"$source`""
$library = "lib /nologo /OUT:`"$out\e_sqlite3.lib`" `"$work\sqlite3.obj`""
$commands = Join-Path $work 'build.cmd'
Set-Content -Path $commands -Encoding ascii -Value "@call `"$environment`" >nul", "@$compile || exit /b 1", "@$library"
& $env:ComSpec /d /c $commands
if ($LASTEXITCODE -ne 0) { throw 'the build of SQLite failed' }
Remove-Item -Recurse -Force $work
Get-ChildItem $out | ForEach-Object { '{0,12:N0} {1}' -f $_.Length, $_.Name }
