# Builds FFmpeg as static libraries, which the libretro core has inside itself (build/FFmpegInside.targets), into
# third_party/ffmpeg-static/<version>/win-x64/ (not committed). It sets up the MSVC compiler and runs build/build-ffmpeg.sh,
# which has the version, the source's hash and the steps, in MSYS2's bash.
# Needs the MSVC build tools and MSYS2 (C:\msys64 or -Msys2) with make, nasm and diffutils: pacman -S make nasm diffutils.
# -Jobs sets the parallel compiles (default 2), -Work the folder where it builds. Linux/macOS: build/build-ffmpeg.sh.
param([int]$Jobs = 2, [string]$Work, [string]$Msys2 = 'C:\msys64', [switch]$Help)
$ErrorActionPreference = 'Stop'
if ($Help) {
    Get-Content $PSCommandPath | Select-Object -First 5 | ForEach-Object { $_ -replace '^# ?', '' }
    exit 0
}

$tools = Join-Path $Msys2 'usr\bin'
foreach ($tool in 'bash', 'make', 'nasm', 'cmp') {
    if (-not (Test-Path (Join-Path $tools "$tool.exe"))) { throw "$tool was not found in $tools (MSYS2: pacman -S make nasm diffutils)" }
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { throw 'The MSVC build tools were not found (Visual Studio Build Tools, "Desktop development with C++")' }
$studio = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $studio) { throw 'Visual Studio has no C++ tools for x64' }
$environment = Join-Path $studio 'VC\Auxiliary\Build\vcvars64.bat'

$commands = Join-Path ([IO.Path]::GetTempPath()) "vitasharp-ffmpeg-$PID.cmd"
$script = (Join-Path $PSScriptRoot 'build-ffmpeg.sh').Replace('\', '/')
# vcvars64.bat calls vswhere by name; VSLANG: configure reads the compiler's version in English
Set-Content -Path $commands -Encoding ascii -Value '@set VSLANG=1033', "@set `"JOBS=$Jobs`"", "@set `"WORK=$($Work.Replace('\', '/'))`"",
    "@set `"PATH=$(Split-Path $vswhere);%PATH%`"", "@call `"$environment`" >nul || exit /b 1", "@set `"PATH=$tools;%PATH%`"", "@bash `"$script`""
try {
    & $env:ComSpec /d /c $commands
    if ($LASTEXITCODE -ne 0) { throw 'the build of FFmpeg failed' }
}
finally { Remove-Item -Force $commands }
