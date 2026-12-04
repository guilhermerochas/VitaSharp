# Builds shaderc as a static library, which the libretro core has inside itself instead of shaderc_shared next to it
# (build/Shaderc.targets), into third_party/shaderc/<version>/<RID>/ (not committed).
# The sources are the official repositories' at the commits in build/shaderc-sources.txt: those of the shaderc in the
# Silk.NET.Shaderc.Native package (ShadercBuildTests fails when the package changes).
# Needs git, Python 3 and the MSVC build tools with CMake. About 250 files: -Jobs sets the parallel compiles (default 2),
# -Work the folder of the sources and objects, which is deleted at the end. Linux/macOS: build/build-shaderc.sh (same steps).
param([int]$Jobs = 2, [string]$Work, [switch]$Help)
$ErrorActionPreference = 'Stop'
if ($Help) {
    Get-Content $PSCommandPath | Select-Object -First 6 | ForEach-Object { $_ -replace '^# ?', '' }
    exit 0
}

$version = '2025.3'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $Work) { $Work = Join-Path $root 'third_party\shaderc\.download' }
$out = Join-Path $root "third_party\shaderc\$version\win-x64"

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { throw 'The MSVC build tools were not found (Visual Studio Build Tools, "Desktop development with C++")' }
$env:PATH = "$(Split-Path $vswhere);$env:PATH" # vcvars64.bat calls it by name
$studio = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.CMake.Project -property installationPath
if (-not $studio) { throw 'Visual Studio has no CMake ("C++ CMake tools for Windows")' }
$environment = Join-Path $studio 'VC\Auxiliary\Build\vcvars64.bat'

# a folder of its own inside -Work: only that one is deleted
$build = Join-Path $Work 'shaderc'
if (Test-Path $build) { Remove-Item -Recurse -Force $build }
New-Item -ItemType Directory -Force $build, $out | Out-Null
$source = Join-Path $build 's'
foreach ($line in Get-Content (Join-Path $PSScriptRoot 'shaderc-sources.txt') | Where-Object { $_ }) {
    $folder, $url, $commit = $line -split ' '
    $path = Join-Path $build $folder
    git init --quiet $path
    if ($LASTEXITCODE -eq 0) { git -C $path -c core.longpaths=true fetch --quiet --depth 1 $url $commit }
    if ($LASTEXITCODE -eq 0) { git -C $path -c core.longpaths=true -c advice.detachedHead=false checkout --quiet $commit }
    if ($LASTEXITCODE -ne 0) { throw "$url has no commit $commit, or it could not be read" }
}

# the static C runtime (/MT), as Native AOT links its own code
$configure = "cmake -G Ninja -S `"$source`" -B `"$build\b`" -DCMAKE_BUILD_TYPE=Release -DSHADERC_ENABLE_SHARED_CRT=OFF " +
    '-DSHADERC_SKIP_TESTS=ON -DSHADERC_SKIP_EXAMPLES=ON -DSHADERC_SKIP_COPYRIGHT_CHECK=ON'
$commands = Join-Path $build 'build.cmd'
Set-Content -Path $commands -Encoding ascii -Value "@call `"$environment`" >nul", "@$configure || exit /b 1",
    "@cmake --build `"$build\b`" --target shaderc_combined --parallel $Jobs"
& $env:ComSpec /d /c $commands
if ($LASTEXITCODE -ne 0) { throw 'the build of shaderc failed' }
Copy-Item "$build\b\libshaderc\shaderc_combined.lib" $out
Remove-Item -Recurse -Force $build
Get-ChildItem $out | ForEach-Object { '{0,12:N0} {1}' -f $_.Length, $_.Name }
