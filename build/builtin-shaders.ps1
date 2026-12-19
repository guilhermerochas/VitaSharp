# Writes the renderer's own shaders again as SPIR-V, with the hash of each one's GLSL (sources.tsv), after a change to
# that GLSL or a new shader in BuiltinShaders.cs (VitaSharp.Desktop builtin-shaders; docs/notes/builtin-shaders.md).
# BuiltinShadersTests fails until the files are written and committed.
# -Out: the output folder; default src/VitaSharp.Renderer.Vulkan/Shaders; its .spv files are replaced.
# Linux/macOS: build/builtin-shaders.sh (same steps).
param([string]$Out = '')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $Out) { $Out = Join-Path $root 'src/VitaSharp.Renderer.Vulkan/Shaders' }
dotnet run --project (Join-Path $root 'src/VitaSharp.Desktop') -c Release -v q -p:UseSharedCompilation=false -- builtin-shaders $Out
if ($LASTEXITCODE -ne 0) { throw 'builtin-shaders failed' }
