#!/usr/bin/env bash
#
# Writes the renderer's own shaders again as SPIR-V, with the hash of each one's GLSL (sources.tsv), after a change to
# that GLSL or a new shader in BuiltinShaders.cs (run by the tests project, the only one with a GLSL compiler; docs/notes/builtin-shaders.md).
# BuiltinShadersTests fails until the files are written and committed.
# Usage: build/builtin-shaders.sh [out folder]   (same as build/builtin-shaders.ps1)
#   out folder: default src/VitaSharp.Renderer.Vulkan/Shaders; its .spv files are replaced.

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '3,7s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  local out="${1:-${ROOT}/src/VitaSharp.Renderer.Vulkan/Shaders}"
  dotnet run --project "${ROOT}/tests/VitaSharp.Tests" -c Release -v q -p:UseSharedCompilation=false -- builtin-shaders "${out}"
}

main "$@"
