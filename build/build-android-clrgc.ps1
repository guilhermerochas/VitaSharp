# Builds libclrgc.so, the standalone segments GC of dotnet/runtime (MIT), for the Android app's GC variant
# -p:VitaSharpGcVariant=clrgc (docs/android/README.md, "GC variants"), arm64-v8a only, into
# third_party/android-clrgc/libs/arm64-v8a/ (not committed). Same as build/build-android-clrgc.sh, which it runs: the
# runtime's native build is Unix-only, so on Windows it runs in WSL (a Linux distribution with git, python3, cmake 3.20+,
# ninja or make, and a Linux Android NDK r27+: the Windows NDK cannot be used there).
# -Ndk: the Linux NDK's path inside WSL (default: ANDROID_NDK_ROOT of the WSL shell).
# -Work: source and build folder inside WSL (default ~/vitasharp-clrgc: the WSL file system builds much faster than
# /mnt/c). -Jobs: parallel compiles (default 2). -Distro: the WSL distribution (default: the default one).
# Usage: build/build-android-clrgc.ps1 [-Ndk PATH] [-Work PATH] [-Jobs N] [-Distro NAME] [-Help]   (same as .sh)
param([string]$Ndk = '', [string]$Work = '~/vitasharp-clrgc', [int]$Jobs = 2, [string]$Distro = '', [switch]$Help)
$ErrorActionPreference = 'Stop'
if ($Help) {
    Get-Content $PSCommandPath -TotalCount 9 | ForEach-Object { $_ -replace '^# ?', '' }
    exit 0
}
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) {
    throw 'WSL not found: the runtime''s native build needs a Linux host (wsl --install, then the tools listed above)'
}
$distroArgs = @()
if ($Distro) {
    $distroArgs = @('-d', $Distro)
}
# the checkout's path inside WSL (C:\x -> /mnt/c/x)
$linuxRoot = (& wsl.exe @distroArgs -- wslpath -a ($root -replace '\\', '/')).Trim()
if ($LASTEXITCODE -ne 0 -or -not $linuxRoot) {
    throw "wslpath failed for $root"
}
$ndkPart = ''
if ($Ndk) {
    $ndkPart = "ANDROID_NDK_ROOT='$Ndk' "
}
# no core dumps from a crashing compiler (they land in %LOCALAPPDATA%\Temp\wsl-crashes)
$command = "ulimit -c 0; echo 0 > /proc/self/coredump_filter; ${ndkPart}WORK=$Work JOBS=$Jobs bash '$linuxRoot/build/build-android-clrgc.sh'"
& wsl.exe @distroArgs -- bash -lc $command
if ($LASTEXITCODE -ne 0) {
    throw 'build-android-clrgc.sh failed'
}
