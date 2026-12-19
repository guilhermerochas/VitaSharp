# Self-contained release builds of VitaSharp (launcher + emulator in one executable). No .NET install is needed to run them.
#   build\publish.ps1                         all platforms, single-file ReadyToRun
#   build\publish.ps1 -Rid win-x64,linux-x64  only these
#   build\publish.ps1 -Aot -Rid win-x64       Native AOT (see below)
#   build\publish.ps1 -Package -Rid win-x64   also build the Windows packages (see below)
#   build\publish.ps1 -Libretro -Rid win-x64  the libretro core and its installer instead of the app (see below)
# Output: artifacts\publish\<rid>\ (override with -Out). ReadyToRun builds can be published for any platform from any
# host; FFmpeg is downloaded for the target platform (macOS uses the system FFmpeg: brew install ffmpeg@8).
#
# -Aot compiles the whole app to native code ahead of time (faster start, less memory, no JIT at run time). Native
# AOT cannot cross-compile between operating systems, so it is used only for platforms of the host OS (Windows: win-*,
# needs the MSVC C++ build tools, e.g. VS 2022 Build Tools with "Desktop development with C++"); the other platforms
# fall back to ReadyToRun with a warning. Debug symbols (.pdb) go to artifacts\publish\<rid>-symbols\.
#
# -Package writes <out>\packages\VitaSharp-<version>-<rid>.zip (a VitaSharp\ folder with the executable, native
# libraries, ffmpeg\, LICENSE and README.md) and, when Inno Setup 6 or 7 is found (ISCC.exe on PATH, in its default
# folder, or named by the ISCC environment variable), the installer VitaSharp-<version>-<rid>-setup.exe. Linux
# (.tar.gz, AppImage) and macOS (.app) packages need Unix file permissions: build them with build/publish.sh --package
# on Linux or macOS.
# -Version names the packages (default: dev). A release version (1.2.3 or 1.2.3-suffix, as cut by
# .github/workflows/release.yml) also becomes the app's version (-p:Version, shown as "VitaSharp 1.2.3+<commit>" in
# the log); dev and ci-<n> builds keep the default 1.0.0. -SkipPublish packages an existing publish output without
# rebuilding.
#
# -Libretro adds one system's files to <out>\vitasharp-libretro\, for people who play only in a libretro frontend: the
# core, to copy by hand (folder core), and the games' installer. The names say the system, so the files of all of them
# fit in one folder, which build\libretro-zip.ps1 packs. The core is Native AOT: only the host's own platform. Same needs
# as -Aot. FFmpeg goes inside the core when build\build-ffmpeg.ps1 was run before. Linux and macOS: build/publish.sh --libretro
# on those systems.
param(
    [string[]]$Rid = @('win-x64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64'),
    [string]$Out = (Join-Path $PSScriptRoot '..\artifacts\publish'),
    [switch]$Aot,
    [switch]$Package,
    [switch]$Libretro,
    [string]$Version = 'dev',
    [switch]$SkipPublish
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src\VitaSharp.Desktop\VitaSharp.Desktop.csproj'
$Out = [IO.Path]::GetFullPath($Out)
$versionProps = @()
if ($Version -match '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$') { $versionProps = @("-p:Version=$Version") }
# MSBuild turns every environment variable into a property, and property names ignore case: a VERSION=ci-12 left in
# the environment would become $(Version) and fail the restore (NU1105 "'ci-12' is not a valid version string", which
# NuGet does not even print: only "RestoreTask returned false but did not log an error"). Hidden from dotnet while
# this script runs, like build/publish.sh does; restored at the end.
$savedEnv = @{ VERSION = $env:VERSION; OUT = $env:OUT }
$env:VERSION = $null; $env:OUT = $null

function Test-AotHost([string]$r) {
    if ($IsLinux) { $hostArch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLower(); return $r -eq "linux-$hostArch" }
    if ($IsMacOS) { return $r -like 'osx-*' }
    return $r -like 'win-*' # Windows PowerShell 5.1 has no $IsWindows
}

function Find-Iscc {
    if ($env:ISCC -and (Test-Path $env:ISCC)) { return $env:ISCC }
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($dir in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, (Join-Path $env:LOCALAPPDATA 'Programs'))) {
        if (-not $dir) { continue }
        foreach ($v in 'Inno Setup 7', 'Inno Setup 6') {
            $p = Join-Path $dir "$v\ISCC.exe"
            if (Test-Path $p) { return $p }
        }
    }
    return $null
}

function New-WindowsPackage([string]$r, [string]$src) {
    $pkgDir = Join-Path $Out 'packages'
    $name = "VitaSharp-$Version-$r"
    $stage = Join-Path $pkgDir "stage\$r\VitaSharp"
    if (Test-Path (Split-Path $stage)) { Remove-Item -Recurse -Force (Split-Path $stage) }
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item -Recurse -Force (Join-Path $src '*') $stage
    Copy-Item (Join-Path $root 'LICENSE'), (Join-Path $root 'README.md') $stage

    $zip = Join-Path $pkgDir "$name.zip"
    if (Test-Path $zip) { Remove-Item -Force $zip }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
    Write-Host ("   {0} ({1:N0} MB)" -f $zip, ((Get-Item $zip).Length / 1MB))

    $iscc = Find-Iscc
    if ($iscc) {
        & $iscc /Q "/DSourceDir=$stage" "/DOutputDir=$pkgDir" "/DAppVersion=$Version" "/DOutputName=$name-setup" (Join-Path $PSScriptRoot 'package\VitaSharp.iss')
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed for $r" }
        $setup = Join-Path $pkgDir "$name-setup.exe"
        Write-Host ("   {0} ({1:N0} MB)" -f $setup, ((Get-Item $setup).Length / 1MB))
    }
    else { Write-Host '   (no installer: Inno Setup not found; install it from https://jrsoftware.org/isinfo.php or `winget install JRSoftware.InnoSetup`)' }
    Remove-Item -Recurse -Force (Join-Path $pkgDir 'stage')
}

# Makes the SQLite that goes inside the libretro core (build\Sqlite.targets), once. Without it (no internet, no compiler) the
# core is built with SQLite next to it.
function Build-CoreSqlite([string]$r) {
    $sqlite = ([xml](Get-Content -Raw (Join-Path $PSScriptRoot 'Sqlite.targets'))).SelectSingleNode('//SqliteVersion').InnerText
    if (Test-Path (Join-Path $root "third_party\sqlite\$sqlite\$r\e_sqlite3.lib")) { return }
    if ($r -ne 'win-x64') { Write-Warning "SQLite was not built for $r, the core needs it next to itself"; return }
    try { & (Join-Path $PSScriptRoot 'build-sqlite.ps1') }
    catch { Write-Warning "SQLite was not built, the core needs it next to itself: $_" }
}

function Publish-Libretro([string]$r, [string]$dest) {
    if (Test-Path $dest) { Remove-Item -Recurse -Force $dest }
    Build-CoreSqlite $r
    $core = Join-Path $root 'src\VitaSharp.Libretro\VitaSharp.Libretro.csproj'
    dotnet publish $core -c Release -r $r -p:VitaSharpAot=true @versionProps -o (Join-Path $dest 'core')
    # the core has FFmpeg inside when build\build-ffmpeg.ps1 was run before (build\FFmpegInside.targets), unless it fails with it
    if ($LASTEXITCODE -ne 0 -and (Test-Path (Join-Path $root "third_party\ffmpeg-static\*\$r\avcodec.lib"))) {
        $warning = if ($env:GITHUB_ACTIONS -eq 'true') { '::warning::' } else { 'warning: ' }
        Write-Host "${warning}the $r core with FFmpeg inside failed, building it with the folder ffmpeg instead"
        if (Test-Path $dest) { Remove-Item -Recurse -Force $dest }
        Remove-Item -Recurse -Force (Join-Path $root "src\VitaSharp.Libretro\obj\Release\*\$r\native") -ErrorAction SilentlyContinue
        dotnet publish $core -c Release -r $r -p:VitaSharpAot=true @versionProps -o (Join-Path $dest 'core') -p:VitaSharpFFmpegInside=false
    }
    if ($LASTEXITCODE -ne 0) { throw "publish of the $r libretro core failed" }
    $setup = Join-Path $root 'src\VitaSharp.LibretroSetup\VitaSharp.LibretroSetup.csproj'
    dotnet publish $setup -c Release -r $r --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded @versionProps -o (Join-Path $dest 'setup')
    if ($LASTEXITCODE -ne 0) { throw "publish of the $r libretro installer failed" }
}

function Copy-LibretroFiles([string]$src, [string]$dir) {
    $core = Join-Path $dir 'core'
    New-Item -ItemType Directory -Force $core | Out-Null
    Copy-Item (Join-Path $src 'core\vitasharp_libretro.dll') $core -Force
    # the version that the frontend shows before it loads the core: a release's, as -p:Version
    $shown = if ($versionProps.Count -gt 0) { $Version } else { '' }
    $info = [IO.File]::ReadAllText((Join-Path $src 'core\vitasharp_libretro.info')) -replace '(?m)^display_version = ""', "display_version = `"$shown`""
    [IO.File]::WriteAllText((Join-Path $core 'vitasharp_libretro.info'), $info)
    foreach ($f in 'shaderc_shared.dll', 'e_sqlite3.dll', 'ffmpeg') {
        $file = Join-Path $src "core\$f"
        if (Test-Path $file) { Copy-Item -Recurse -Force $file $core }
    }
    # where this system's FFmpeg is, and its license when it is inside the core (build\FFmpegInside.targets)
    $notices = @{ 'FFmpeg.txt' = 'FFmpeg-Windows.txt'; 'FFmpeg-LICENSE-LGPL.txt' = 'FFmpeg-LICENSE-LGPL.txt' }
    foreach ($f in $notices.Keys) {
        $file = Join-Path $src "core\$f"
        if (Test-Path $file) { Copy-Item -Force $file (Join-Path $dir $notices[$f]) }
    }
    Copy-Item (Join-Path $src 'setup\VitaSharp.LibretroSetup.exe') (Join-Path $dir 'VitaSharp-Instalador-Windows.exe') -Force
    Write-Host "   $dir"
}

if (($Aot -or $Libretro) -and -not ($IsLinux -or $IsMacOS)) {
    # the ILCompiler finds link.exe through vcvarsall.bat, which runs vswhere.exe by name: make sure it is on PATH
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if (Test-Path (Join-Path $installer 'vswhere.exe')) { $env:PATH = "$installer;$env:PATH" }
}

try {
    foreach ($r in $Rid) {
        $dest = Join-Path $Out $r
        if ($Libretro) {
            if ($r -notlike 'win-*') { Write-Warning "$r`: the Linux and macOS libretro files are made by build/publish.sh --libretro on that system, skipped"; continue }
            if (-not (Test-AotHost $r)) { Write-Warning "$r`: the libretro core has to be built on that system, skipped"; continue }
            Write-Host "== $r libretro core and installer"
            if (-not $SkipPublish) { Publish-Libretro $r "$dest-libretro" }
            Copy-LibretroFiles "$dest-libretro" (Join-Path $Out 'vitasharp-libretro')
            continue
        }

        if ($SkipPublish) {
            if (-not (Test-Path (Join-Path $dest '*'))) { throw "-SkipPublish: nothing published in $dest" }
        }
        elseif ($Aot -and (Test-AotHost $r)) {
            Write-Host "== $r (Native AOT)"
            dotnet publish $project -c Release -r $r -p:VitaSharpRelease=true -p:VitaSharpAot=true @versionProps -o $dest
            if ($LASTEXITCODE -ne 0) { throw "publish $r failed" }
            $symbols = Join-Path $Out "$r-symbols"
            New-Item -ItemType Directory -Force $symbols | Out-Null
            Get-ChildItem $dest -File | Where-Object { $_.Extension -in '.pdb', '.dbg' -or $_.Name -like '*.dSYM' } | Move-Item -Destination $symbols -Force
            Get-ChildItem $dest -Directory -Filter '*.dSYM' | Move-Item -Destination $symbols -Force
        }
        else {
            if ($Aot) { Write-Warning "$r`: Native AOT cannot be cross-compiled from this OS, publishing ReadyToRun instead (build it on $r for AOT)" }
            Write-Host "== $r (ReadyToRun)"
            dotnet publish $project -c Release -r $r -p:VitaSharpRelease=true -p:DebugType=embedded @versionProps -o $dest
            if ($LASTEXITCODE -ne 0) { throw "publish $r failed" }
        }

        if ($Package) {
            if ($r -like 'win-*') { Write-Host "== $r package"; New-WindowsPackage $r $dest }
            else { Write-Warning "$r`: Linux/macOS packages need Unix file permissions, build them with build/publish.sh --package on Linux or macOS" }
        }
    }
}
finally {
    $env:VERSION = $savedEnv.VERSION; $env:OUT = $savedEnv.OUT
}
