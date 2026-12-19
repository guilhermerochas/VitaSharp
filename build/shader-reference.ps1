# Records the frozen shader references missing from tests/VitaSharp.Tests/Fixtures/ShaderReference: the SPIR-V glslang
# writes for the programs of the pixel comparisons (SpirvDirectParityTests), one .pack and one .tsv per family.
# A module already there is never replaced. Nothing writes GLSL any more, so a program without a reference is refused and
# told by name: check it by the value it must give (docs/development.md). Needs the software Vulkan driver of the tests.
# Usage: build/shader-reference.ps1 [-Help] [family...]   (same as build/shader-reference.sh)
#   family: the ShaderReference trait of the tests to run, e.g. flow (default: every family that has a .tsv)
param(
    [switch]$Help,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Family = @()
)
$ErrorActionPreference = 'Stop'
if ($Help) {
    Get-Content $PSCommandPath -TotalCount 6 | ForEach-Object { $_ -replace '^# ?', '' }
    exit 0
}
$root = Split-Path -Parent $PSScriptRoot
$folder = 'tests/VitaSharp.Tests/Fixtures/ShaderReference'
$code = 1
Push-Location $root
$previous = $env:VITASHARP_SHADER_REFERENCE
try {
    if (-not $Family) { $Family = @(Get-ChildItem $folder -Filter '*.tsv' | ForEach-Object { $_.BaseName }) }
    $filter = ($Family | ForEach-Object { "ShaderReference=$_" }) -join '|'
    $env:VITASHARP_SHADER_REFERENCE = 'record'
    dotnet test tests/VitaSharp.Tests -c Release -m:2 -p:UseSharedCompilation=false --filter $filter '--' RunConfiguration.TreatNoTestsAsError=true
    $code = $LASTEXITCODE
    if ($code -eq 0) { git status --short '--' $folder }
}
finally {
    $env:VITASHARP_SHADER_REFERENCE = $previous
    Pop-Location
}
exit $code
