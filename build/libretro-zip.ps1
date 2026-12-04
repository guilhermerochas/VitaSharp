# Packs the libretro core and the games' installers into one vitasharp-libretro.zip, with the readme: the folder that
# build\publish.ps1 -Libretro fills, with the files of as many systems as were built. A missing system gives a warning.
# The programs of Linux and macOS stay executable.
# Usage: build\libretro-zip.ps1 [folder] [zip]   (same as build/libretro-zip.sh)
# Default: artifacts\publish\vitasharp-libretro artifacts\publish\packages\vitasharp-libretro.zip
param(
    [string]$Files = (Join-Path $PSScriptRoot '../artifacts/publish/vitasharp-libretro'),
    [string]$Zip = (Join-Path $PSScriptRoot '../artifacts/publish/packages/vitasharp-libretro.zip')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$folder = 'vitasharp-libretro'
$Files = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Files)
$Zip = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Zip)

$warning = if ($env:GITHUB_ACTIONS -eq 'true') { '::warning::' } else { 'warning: ' }
$systems = [ordered]@{ Windows = 'dll'; Linux = 'so'; macOS = 'dylib' }
$missing = @($systems.Keys | Where-Object { -not (Test-Path (Join-Path $Files "core/vitasharp_libretro.$($systems[$_])")) })
foreach ($system in $missing) { Write-Host "$warning$folder.zip has no ${system}: its core was not built" }
if ($missing.Count -eq $systems.Count) { throw "no core in $Files" }

$entries = [ordered]@{
    'LICENSE'            = Join-Path $PSScriptRoot '../LICENSE'
    'LEIA-ME-README.txt' = Join-Path $PSScriptRoot 'package/libretro-readme.txt'
}
$base = (Get-Item $Files).FullName.TrimEnd('\', '/').Length + 1
foreach ($file in Get-ChildItem -Recurse -File $Files) {
    $entries[$file.FullName.Substring($base).Replace('\', '/')] = $file.FullName
}

New-Item -ItemType Directory -Force (Split-Path $Zip) | Out-Null
if (Test-Path $Zip) { Remove-Item -Force $Zip }
$archive = [IO.Compression.ZipFile]::Open($Zip, 'Create')
try {
    foreach ($name in $entries.Keys) {
        $entry = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $entries[$name], "$folder/$name", 'Optimal')
        # a regular file, rwxr-xr-x for the programs and rw-r--r-- for the rest
        $mode = if ($name -like 'VitaSharp-Instalador-*') { 0x81ED } else { 0x81A4 }
        $entry.ExternalAttributes = [BitConverter]::ToInt32([BitConverter]::GetBytes([uint32]($mode * 65536)), 0)
    }
}
finally { $archive.Dispose() }

# unzip and macOS read those permissions only in entries "made by Unix" (3), which .NET does not write on Windows
$stream = [IO.File]::Open($Zip, 'Open', 'ReadWrite')
try {
    $reader = New-Object IO.BinaryReader $stream
    $stream.Position = $stream.Length - 22 + 10 # the end record: it has no comment
    $count = $reader.ReadUInt16()
    $stream.Position += 4
    $at = $reader.ReadUInt32()
    for ($i = 0; $i -lt $count; $i++) {
        $stream.Position = $at + 5
        $stream.WriteByte(3)
        $stream.Position = $at + 28
        $at += 46 + $reader.ReadUInt16() + $reader.ReadUInt16() + $reader.ReadUInt16()
    }
}
finally { $stream.Dispose() }
Write-Host ("{0} ({1:N0} MB)" -f $Zip, ((Get-Item $Zip).Length / 1MB))
