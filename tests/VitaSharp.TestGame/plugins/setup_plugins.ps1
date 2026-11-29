<#
.SYNOPSIS
    Sets up the test game's plugins (README.md, "Plugins") in a VitaSharp data folder.

.DESCRIPTION
    Usage: plugins\setup_plugins.ps1 <data folder> <ur0|ux0|both> <on|off>
      ur0 | ux0  the configuration is ur0:tai/config.txt or ux0:tai/config.txt (the modules next to it)
      both       both configurations, each naming the modules next to it: ux0:tai is the one that counts
      on | off   what the app expects: the plugins loaded (VitaSharp: --kernel-plugins=on) or no plugin loaded

    Copies the built modules (build\plugins) into ur0:tai and/or ux0:tai, writes the plugin configuration
    (config.txt) and the expectation the app's "kplugin" area checks against (ux0:data/VSTEST/kplugin_expect.txt).
    It also removes the emulator's own copy of an earlier configuration (ur0:kernel_plugins/config.txt), so the
    configuration written here is the one read. Nothing outside <data folder>\fs is touched.
#>
param(
    [Parameter(Mandatory = $true, Position = 0)][string]$Data,
    [Parameter(Mandatory = $true, Position = 1)][ValidateSet("ur0", "ux0", "both")][string]$Where,
    [Parameter(Mandatory = $true, Position = 2)][ValidateSet("on", "off")][string]$Expect
)

$ErrorActionPreference = "Stop"

$builtDir = Join-Path $PSScriptRoot "..\build\plugins"
$titleId = "VSTEST001"
$modules = @("testkmod.skprx", "testkorder.skprx", "testkfail.skprx", "testknores.skprx", "testkorphan.skprx",
    "testkcorrupt.skprx", "testumod.suprx", "testumod_all.suprx", "testumod_other.suprx")

if (-not (Test-Path (Join-Path $builtDir "testkmod.skprx")))
{
    throw "setup_plugins.ps1: no $builtDir\testkmod.skprx (build the test game first)"
}

# Copies the modules into <fs>\<root>\tai and writes the configuration there, naming them as <root>:tai/<file>.
function Write-PluginConfiguration([string]$fs, [string]$root)
{
    $tai = Join-Path $fs "$root\tai"
    New-Item -ItemType Directory -Force $tai | Out-Null
    foreach ($module in $modules)
    {
        Copy-Item (Join-Path $builtDir $module) (Join-Path $tai $module) -Force
    }
    $lines = @(
        "# VitaSharp test game plugins (tests/VitaSharp.TestGame/plugins/setup_plugins.sh)",
        "*KERNEL",
        "${root}:tai/testkmod.skprx",
        "${root}:tai/testkmissing.skprx",
        "${root}:tai/testkcorrupt.skprx",
        "${root}:tai/testkorphan.skprx",
        "${root}:tai/testkfail.skprx",
        "${root}:tai/testknores.skprx",
        "${root}:tai/testkorder.skprx",
        "*ALL",
        "${root}:tai/testumod_all.suprx",
        "*$titleId",
        "${root}:tai/testumod.suprx",
        "*NPXS19999",
        "${root}:tai/testumod_other.suprx"
    )
    [System.IO.File]::WriteAllText((Join-Path $tai "config.txt"), ($lines -join "`n") + "`n")
    Write-Output "wrote $tai\config.txt"
}

$fs = Join-Path $Data "fs"
foreach ($old in @("ur0\tai\config.txt", "ux0\tai\config.txt", "ur0\kernel_plugins\config.txt", "ur0\kernel_plugins\config.txt.bak"))
{
    $path = Join-Path $fs $old
    if (Test-Path $path)
    {
        Remove-Item $path -Force
    }
}

$readRoot = $Where
if ($Where -eq "both")
{
    Write-PluginConfiguration $fs "ur0"
    Write-PluginConfiguration $fs "ux0"
    $readRoot = "ux0"
}
else
{
    Write-PluginConfiguration $fs $Where
}

$expectation = "off"
if ($Expect -eq "on")
{
    $expectation = "on $readRoot"
}
$dataDir = Join-Path $fs "ux0\data\VSTEST"
New-Item -ItemType Directory -Force $dataDir | Out-Null
[System.IO.File]::WriteAllText((Join-Path $dataDir "kplugin_expect.txt"), "$expectation`n")
Write-Output "expectation: $expectation"
