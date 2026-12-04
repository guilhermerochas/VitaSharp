#!/usr/bin/env bash
#
# Packs the libretro core and the games' installers into one vitasharp-libretro.zip, with the readme: the folder that
# build/publish.sh --libretro fills, with the files of as many systems as were built. A missing system gives a warning.
# The programs of Linux and macOS stay executable. Needs zip (Git Bash on Windows: runs build/libretro-zip.ps1).
# Usage: build/libretro-zip.sh [folder] [zip]   (same as build/libretro-zip.ps1)
# Default: artifacts/publish/vitasharp-libretro artifacts/publish/packages/vitasharp-libretro.zip

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly FOLDER=vitasharp-libretro

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '3,8s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  local files="${1:-${ROOT}/artifacts/publish/${FOLDER}}"
  local archive="${2:-${ROOT}/artifacts/publish/packages/${FOLDER}.zip}"
  case "$(uname -s)" in
    MINGW* | MSYS* | CYGWIN*)
      powershell.exe -NoProfile -File "$(cygpath -w "${ROOT}/build/libretro-zip.ps1")" "$(cygpath -w "${files}")" \
        "$(cygpath -w "${archive}")"
      return
      ;;
  esac

  local stage system warning='warning: ' found=0
  if [[ "${GITHUB_ACTIONS:-}" == true ]]; then
    warning='::warning::'
  fi
  for system in Windows:dll Linux:so macOS:dylib; do
    if [[ -f "${files}/core/vitasharp_libretro.${system#*:}" ]]; then
      found=1
    else
      echo "${warning}${FOLDER}.zip has no ${system%:*}: its core was not built"
    fi
  done
  if ((found == 0)); then
    echo "error: no core in ${files}" >&2
    return 1
  fi

  mkdir -p "$(dirname "${archive}")"
  archive="$(cd "$(dirname "${archive}")" && pwd)/$(basename "${archive}")"
  stage="$(mktemp -d)"
  mkdir "${stage}/${FOLDER}"
  cp -R "${files}/." "${stage}/${FOLDER}/"
  cp "${ROOT}/LICENSE" "${stage}/${FOLDER}/"
  cp "${ROOT}/build/package/libretro-readme.txt" "${stage}/${FOLDER}/LEIA-ME-README.txt"
  find "${stage}/${FOLDER}" -type d -exec chmod 755 {} +
  find "${stage}/${FOLDER}" -type f -exec chmod 644 {} +
  find "${stage}/${FOLDER}" -type f -name 'VitaSharp-Instalador-*' -exec chmod 755 {} +
  rm -f "${archive}"
  (cd "${stage}" && zip -qrX "${archive}" "${FOLDER}")
  rm -rf "${stage}"
  echo "${archive} ($(du -h "${archive}" | cut -f1))"
}

main "$@"
