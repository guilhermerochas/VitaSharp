#!/usr/bin/env bash
#
# Builds shaderc as a static library into third_party/shaderc/<version>/<RID>/ (not committed). On Windows the libretro core
# has it inside itself (build/Shaderc.targets, build/build-shaderc.ps1); on Linux and macOS it still uses shaderc_shared.
# The sources are the official repositories' at the commits in build/shaderc-sources.txt: those of the shaderc in the
# Silk.NET.Shaderc.Native package (ShadercBuildTests fails when the package changes).
# Needs git, Python 3, CMake and a C++ compiler. JOBS sets the parallel compiles (default 2), WORK the folder of the sources
# and objects, which is deleted at the end. Usage: build/build-shaderc.sh   (same steps as build/build-shaderc.ps1)

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly VERSION='2025.3'

#######################################
# The .NET runtime identifier of this machine.
# Outputs:
#   linux-x64, osx-arm64... to stdout.
#######################################
runtime_identifier() {
  local system=linux
  local machine=x64
  case "$(uname -s)" in
    Darwin) system=osx ;;
  esac
  case "$(uname -m)" in
    arm64 | aarch64) machine=arm64 ;;
  esac
  printf '%s-%s' "${system}" "${machine}"
}

#######################################
# Reads every source at its commit.
# Arguments:
#   The folder for them.
#######################################
fetch_sources() {
  local folder url commit
  while read -r folder url commit || [[ -n "${folder}" ]]; do
    if [[ -n "${folder}" ]]; then
      commit="${commit%$'\r'}"
      git init --quiet "$1/${folder}"
      git -C "$1/${folder}" fetch --quiet --depth 1 "${url}" "${commit}"
      git -C "$1/${folder}" -c advice.detachedHead=false checkout --quiet "${commit}"
    fi
  done <"${ROOT}/build/shaderc-sources.txt"
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '3,8s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  # a folder of its own inside WORK: only that one is deleted
  local build="${WORK:-${ROOT}/third_party/shaderc/.download}/shaderc"
  local out
  out="${ROOT}/third_party/shaderc/${VERSION}/$(runtime_identifier)"
  rm -rf "${build:?}"
  mkdir -p "${build}" "${out}"
  fetch_sources "${build}"

  cmake -S "${build}/s" -B "${build}/b" -DCMAKE_BUILD_TYPE=Release -DCMAKE_POSITION_INDEPENDENT_CODE=ON \
    -DSHADERC_SKIP_TESTS=ON -DSHADERC_SKIP_EXAMPLES=ON \
    -DSHADERC_SKIP_COPYRIGHT_CHECK=ON
  cmake --build "${build}/b" --target shaderc_combined --parallel "${JOBS:-2}"
  cp "${build}/b/libshaderc/libshaderc_combined.a" "${out}/"
  rm -rf "${build:?}"
  ls -l "${out}"
}

main "$@"
