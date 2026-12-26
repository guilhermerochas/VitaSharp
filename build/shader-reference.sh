#!/usr/bin/env bash
#
# Records the frozen shader references missing from tests/VitaSharp.Tests/Fixtures/ShaderReference: the SPIR-V glslang
# writes for the programs of the pixel comparisons (SpirvDirectParityTests), one .pack and one .tsv per family.
# A module already there is never replaced. Nothing writes GLSL any more, so a program without a reference is refused and
# told by name: check it by the value it must give (docs/development.md). Needs the software Vulkan driver of the tests.
# Usage: build/shader-reference.sh [--help] [family...]   (same as build/shader-reference.ps1)
#   family: the ShaderReference trait of the tests to run, e.g. flow (default: every family that has a .tsv)

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly FOLDER="tests/VitaSharp.Tests/Fixtures/ShaderReference"

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '3,8s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  cd "${ROOT}"
  local filter='' table family
  if [[ $# -eq 0 ]]; then
    for table in "${FOLDER}"/*.tsv; do
      family="$(basename "${table}" .tsv)"
      filter="${filter:+${filter}|}ShaderReference=${family}"
    done
  else
    for family in "$@"; do
      filter="${filter:+${filter}|}ShaderReference=${family}"
    done
  fi
  VITASHARP_SHADER_REFERENCE=record dotnet test tests/VitaSharp.Tests -c Release -m:2 -p:UseSharedCompilation=false \
    --filter "${filter}" -- RunConfiguration.TreatNoTestsAsError=true
  git status --short -- "${FOLDER}"
}

main "$@"
