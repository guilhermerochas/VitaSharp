#!/usr/bin/env bash
#
# Builds SQLite as a static library into third_party/sqlite/<version>/<RID>/ (not committed). On Windows the libretro core
# has it inside itself (build/Sqlite.targets, build/build-sqlite.ps1); on Linux and macOS it still uses e_sqlite3 next to it.
# The source is sqlite.org's, of the version in the SourceGear.sqlite3 package and with its options
# (build/sqlite-options.txt; SqliteBuildTests fails when the package changes). SHA-256 of sqlite3.c, whose SHA3-256 is the
# one published in https://sqlite.org/releaselog/3_50_4.html.
# Needs curl, unzip and a C compiler (CC, default cc). Usage: build/build-sqlite.sh   (same steps as build/build-sqlite.ps1)

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly VERSION='3.50.4'
readonly ARCHIVE='sqlite-amalgamation-3500400'
readonly URL="https://sqlite.org/2025/${ARCHIVE}.zip"
readonly SOURCE_HASH='e3f5d6901e7492af4a1fc8c4d745cae84c264942524c3fbfc02b82a5ca8818c8'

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
# The SHA-256 of a file.
# Arguments:
#   The file.
# Outputs:
#   The hash to stdout.
#######################################
sha256_of() {
  if command -v sha256sum >/dev/null; then
    sha256sum "$1" | cut -d ' ' -f 1
  else
    shasum -a 256 "$1" | cut -d ' ' -f 1
  fi
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '3,8s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  local work="${ROOT}/third_party/sqlite/.download"
  local out
  out="${ROOT}/third_party/sqlite/${VERSION}/$(runtime_identifier)"
  rm -rf "${work:?}"
  mkdir -p "${work}" "${out}"
  curl -fsSL -o "${work}/${ARCHIVE}.zip" "${URL}"
  unzip -q "${work}/${ARCHIVE}.zip" -d "${work}"
  local source="${work}/${ARCHIVE}/sqlite3.c"
  local hash
  hash="$(sha256_of "${source}")"
  if [[ "${hash}" != "${SOURCE_HASH}" ]]; then
    echo "sqlite3.c has SHA-256 ${hash}, not ${SOURCE_HASH}" >&2
    return 1
  fi

  local -a options=()
  local option
  while IFS= read -r option || [[ -n "${option}" ]]; do
    option="${option%$'\r'}"
    if [[ -n "${option}" ]]; then
      options+=("-D${option}")
    fi
  done <"${ROOT}/build/sqlite-options.txt"
  "${CC:-cc}" -O2 -fPIC "${options[@]}" -c "${source}" -o "${work}/sqlite3.o"
  rm -f "${out}/libe_sqlite3.a"
  ar rcs "${out}/libe_sqlite3.a" "${work}/sqlite3.o"
  rm -rf "${work:?}"
  ls -l "${out}"
}

main "$@"
