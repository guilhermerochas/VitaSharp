# Refuses a vitasharp-libretro.zip with a file missing, empty, or that does not belong there. A system whose core was not built
# is only said; one that is there needs its core, its installer and its notices. The release runs it before publishing.
# Usage: build\check-libretro-zip.ps1 [zip] [version] [SHA256SUMS.txt]   (same as build/check-libretro-zip.sh)
# With a version, the core's .info has to show it; with the sums, the zip has to be the one listed there.
# Default: artifacts\publish\packages\vitasharp-libretro.zip
param(
    [string]$Zip = (Join-Path $PSScriptRoot '../artifacts/publish/packages/vitasharp-libretro.zip'),
    [string]$Version = '',
    [string]$Sums = ''
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$folder = 'vitasharp-libretro'
$Zip = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Zip)
$problems = New-Object Collections.Generic.List[string]
$files = New-Object 'Collections.Generic.Dictionary[string,string]' ([StringComparer]::Ordinal)

function Test-Has([string]$name) { return $files.ContainsKey($name) }
function Test-Needed([string]$name) { if (-not (Test-Has $name)) { $problems.Add("missing or empty: $name") } }

# not Get-FileHash: a Windows PowerShell started from PowerShell 7 inherits its module folders and does not find it
function Get-Sum([string]$file) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = $null
    try {
        $stream = [IO.File]::OpenRead($file)
        return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '')
    }
    finally {
        if ($stream) { $stream.Dispose() }
        $sha.Dispose()
    }
}

# the same list as build\publish -Libretro and build\libretro-zip fill
$belongs = '^(LICENSE|LEIA-ME-README\.txt|FFmpeg-(LICENSE-LGPL|Windows|Linux|macOS)\.txt' +
    '|VitaSharp-Instalador-(Windows\.exe|Linux|macOS)|core/vitasharp_libretro\.(info|dll|so|dylib)' +
    '|core/e_sqlite3\.dll|core/libe_sqlite3\.(so|dylib)' +
    '|core/ffmpeg/(LICENSE\.txt|(avcodec|avformat|avutil|swresample|swscale)-[0-9]+\.dll|lib(avcodec|avformat|avutil|swresample|swscale)\.so\.[0-9]+))$'

$archive = [IO.Compression.ZipFile]::OpenRead($Zip)
try {
    foreach ($entry in $archive.Entries) {
        if ($entry.FullName.EndsWith('/')) { continue }
        $name = if ($entry.FullName.StartsWith("$folder/", [StringComparison]::Ordinal)) { $entry.FullName.Substring($folder.Length + 1) } else { '' }
        if ($name -cnotmatch $belongs) { $problems.Add("does not belong in the package: $($entry.FullName)"); continue }
        if ($entry.Length -eq 0) { continue }
        $files[$name] = ''
        if ($name -cmatch '^FFmpeg-(Windows|Linux|macOS)\.txt$|\.info$') {
            $reader = New-Object IO.StreamReader $entry.Open()
            try { $files[$name] = $reader.ReadToEnd() } finally { $reader.Dispose() }
        }
    }
}
finally { $archive.Dispose() }

foreach ($name in 'LICENSE', 'LEIA-ME-README.txt', 'core/vitasharp_libretro.info') { Test-Needed $name }
$systems = @(
    @{ Name = 'Windows'; Installer = 'VitaSharp-Instalador-Windows.exe'; Core = 'vitasharp_libretro.dll'; Codec = 'avcodec-[0-9]+\.dll' }
    @{ Name = 'Linux'; Installer = 'VitaSharp-Instalador-Linux'; Core = 'vitasharp_libretro.so'; Codec = 'libavcodec\.so\.[0-9]+' }
    @{ Name = 'macOS'; Installer = 'VitaSharp-Instalador-macOS'; Core = 'vitasharp_libretro.dylib'; Codec = '' }
)
$count = 0
foreach ($system in $systems) {
    $notice = "FFmpeg-$($system.Name).txt"
    $own = @($system.Installer, "core/$($system.Core)", $notice)
    if (@($own | Where-Object { Test-Has $_ }).Count -eq 0) { Write-Host "$folder.zip has no $($system.Name)"; continue }
    $count++
    foreach ($name in $own) { Test-Needed $name }
    if ($system.Codec) {
        Test-Needed 'core/ffmpeg/LICENSE.txt'
        if (@($files.Keys | Where-Object { $_ -cmatch "^core/ffmpeg/$($system.Codec)$" }).Count -eq 0) {
            $problems.Add("missing or empty: $($system.Name)'s libraries in core/ffmpeg")
        }
    }
    # an FFmpeg inside the core: its license goes along
    if ((Test-Has $notice) -and $files[$notice].Contains('FFmpeg-LICENSE-LGPL.txt')) { Test-Needed 'FFmpeg-LICENSE-LGPL.txt' }
}
if ($count -eq 0) { $problems.Add("no system's core") }

if ($Version) {
    $info = if (Test-Has 'core/vitasharp_libretro.info') { $files['core/vitasharp_libretro.info'] } else { '' }
    $shown = [regex]::Match($info, '(?m)^display_version = "(.*)"\r?$').Groups[1].Value
    if ($shown -cne $Version) { $problems.Add("the core's .info shows version '$shown', not '$Version'") }
}
if ($Sums) {
    $zipName = [regex]::Escape([IO.Path]::GetFileName($Zip))
    $line = @(Get-Content $Sums | Where-Object { $_ -cmatch "^[0-9a-f]{64} [ *]$zipName$" })
    if ($line.Count -ne 1 -or $line[0].Substring(0, 64) -ne (Get-Sum $Zip)) {
        $problems.Add("the zip is not the one in $([IO.Path]::GetFileName($Sums))")
    }
}
if ($problems.Count -gt 0) {
    foreach ($problem in $problems) { Write-Host "error: $problem" }
    exit 1
}
Write-Host "$folder.zip: ok ($count systems)"
