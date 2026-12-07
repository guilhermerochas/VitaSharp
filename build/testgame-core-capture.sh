#!/usr/bin/env bash
#
# Runs the test game (tests/VitaSharp.TestGame, VSTEST001) through the libretro core twice, with "Gravar tudo" off and
# with it on for the whole run, and checks that the capture changes none of its results: build/testgame-compare.sh
# compares the two results.txt as a run is compared with a real console's (expected/volatile.txt is not compared).
# It is the suite's tests LibretroCoreTests.TheTestGame* (Category=Slow): that one, and the F8 capture of the files area
# saying how far each opened file was read (TheTestGameCaptureSaysHowFarEachFileWasRead).
# Same as build/testgame-core-capture.ps1.
# Usage: build/testgame-core-capture.sh <VitaSharpTest.vpk> [output folder]
#   output folder: gets the test's build, its log (testgame-core-capture.log) and the trx (default a temporary folder).
# Requirements: the .NET SDK, bash, a Vulkan device (a software one is enough: Windows SwiftShader or Mesa lavapipe,
# Linux Mesa lavapipe, macOS MoltenVK) and shaderc; the VPK from tests/VitaSharp.TestGame/build.sh or the CI artifact
# testgame-vpk. A run takes a few minutes per pass.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR
readonly TEST_NAME='LibretroCoreTests.TheTestGame'

#######################################
# Prints the usage (the header above).
#######################################
usage() {
  sed -n '3,14p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    usage
    return 0
  fi
  if [[ $# -lt 1 ]]; then
    usage >&2
    return 2
  fi
  local vpk="$1"
  local out="${2:-}"
  if [[ ! -f "${vpk}" ]]; then
    echo "testgame-core-capture: no VPK at ${vpk} (build it with tests/VitaSharp.TestGame/build.sh)" >&2
    return 2
  fi
  vpk="$(cd "$(dirname "${vpk}")" && pwd)/$(basename "${vpk}")"
  if [[ -z "${out}" ]]; then
    out="$(mktemp -d)"
  fi
  mkdir -p "${out}"
  out="$(cd "${out}" && pwd)"
  echo "testgame-core-capture: ${vpk} -> ${out}"
  local status=0
  VITASHARP_TESTGAME_VPK="${vpk}" DOTNET_DbgEnableMiniDump=0 dotnet test "${SCRIPT_DIR}/../tests/VitaSharp.Tests" -c Release \
    -m:2 -p:UseSharedCompilation=false -o "${out}/bin" --filter "FullyQualifiedName~${TEST_NAME}" \
    --logger "trx;LogFileName=${out}/testgame-core-capture.trx" >"${out}/testgame-core-capture.log" 2>&1 || status=$?
  tail -n 5 "${out}/testgame-core-capture.log"
  if grep -q 'Skipped\|Ignorado' "${out}/testgame-core-capture.log" && ! grep -q 'Passed\|Aprovado' "${out}/testgame-core-capture.log"; then
    echo "testgame-core-capture: the test was skipped (see the log for what is missing)" >&2
    return 1
  fi
  if [[ "${status}" -ne 0 ]]; then
    echo "testgame-core-capture: FAIL (log ${out}/testgame-core-capture.log)" >&2
    return 1
  fi
  echo "testgame-core-capture: ok"
}

main "$@"
