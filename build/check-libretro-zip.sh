#!/usr/bin/env bash
#
# Refuses a vitasharp-libretro.zip with a file missing, empty, or that does not belong there. A system whose core was not built
# is only said; one that is there needs its core, its installer and its notices. The release runs it before publishing.
# Usage: build/check-libretro-zip.sh [zip] [version] [SHA256SUMS.txt]   (same as build/check-libretro-zip.ps1)
# With a version, the core's .info has to show it; with the sums, the zip has to be the one listed there.
# Needs unzip (Git Bash on Windows without it, as on GitHub's machines: runs build/check-libretro-zip.ps1).
# Default: artifacts/publish/packages/vitasharp-libretro.zip

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly FOLDER=vitasharp-libretro
FILES=""
FAILED=0

refuse() {
  echo "error: $1" >&2
  FAILED=1
}

#######################################
# Tells whether the zip has a file of this name, with something in it. In the shell alone: it is asked some thirty
# times, and each process is slow to start on Windows.
#######################################
has() {
  local size name
  while read -r size name; do
    if [[ "${size}" != 0 && "${name}" == "${FOLDER}/$1" ]]; then
      return 0
    fi
  done <<< "${FILES}"
  return 1
}

need() {
  if ! has "$1"; then
    refuse "missing or empty: $1"
  fi
}

#######################################
# Tells whether a file may be in the package: the same list as build/publish --libretro and build/libretro-zip fill.
#######################################
belongs() {
  case "$1" in
    LICENSE | LEIA-ME-README.txt | FFmpeg-LICENSE-LGPL.txt | FFmpeg-Windows.txt | FFmpeg-Linux.txt | FFmpeg-macOS.txt) ;;
    VitaSharp-Instalador-Windows.exe | VitaSharp-Instalador-Linux | VitaSharp-Instalador-macOS) ;;
    core/vitasharp_libretro.info | core/vitasharp_libretro.dll | core/vitasharp_libretro.so | core/vitasharp_libretro.dylib) ;;
    core/e_sqlite3.dll | core/libe_sqlite3.so | core/libe_sqlite3.dylib) ;;
    *) [[ "$1" =~ ^core/ffmpeg/(LICENSE\.txt|(avcodec|avformat|avutil|swresample|swscale)-[0-9]+\.dll|lib(avcodec|avformat|avutil|swresample|swscale)\.so\.[0-9]+)$ ]] ;;
  esac
}

#######################################
# Checks one system's files.
# Arguments:
#   System, installer, core, a pattern of its avcodec in the folder ffmpeg ("" when it has none).
# Returns:
#   1 when the zip has nothing of that system.
#######################################
check_system() {
  local system="$1" installer="$2" core="$3" codec="$4"
  if ! has "${installer}" && ! has "core/${core}" && ! has "FFmpeg-${system}.txt"; then
    echo "${FOLDER}.zip has no ${system}"
    return 1
  fi
  need "${installer}"
  need "core/${core}"
  need "FFmpeg-${system}.txt"
  if [[ -n "${codec}" ]]; then
    need core/ffmpeg/LICENSE.txt
    if ! grep -qE "^[1-9][0-9]* ${FOLDER}/core/ffmpeg/${codec}\$" <<< "${FILES}"; then
      refuse "missing or empty: ${system}'s libraries in core/ffmpeg"
    fi
  fi
  # an FFmpeg inside the core: its license goes along
  if has "FFmpeg-${system}.txt" && unzip -p "${ZIP}" "${FOLDER}/FFmpeg-${system}.txt" | grep FFmpeg-LICENSE-LGPL.txt >/dev/null; then
    need FFmpeg-LICENSE-LGPL.txt
  fi
}

sum_of() {
  if command -v sha256sum >/dev/null; then
    sha256sum < "$1" | cut -d ' ' -f 1
  else
    shasum -a 256 < "$1" | cut -d ' ' -f 1
  fi
}

#######################################
# The check on a Windows without unzip: the same one in PowerShell, with the problems on stderr as here.
# Returns:
#   What build/check-libretro-zip.ps1 returns.
#######################################
check_with_powershell() {
  local version="$1" sums="$2" line
  local arguments=(-Zip "$(cygpath -w "${ZIP}")")
  if [[ -n "${version}" ]]; then
    arguments+=(-Version "${version}")
  fi
  if [[ -n "${sums}" ]]; then
    arguments+=(-Sums "$(cygpath -w "${sums}")")
  fi
  powershell.exe -NoProfile -File "$(cygpath -w "${ROOT}/build/check-libretro-zip.ps1")" "${arguments[@]}" | tr -d '\r' \
    | while IFS= read -r line; do
      if [[ "${line}" == "error: "* ]]; then
        echo "${line}" >&2
      else
        echo "${line}"
      fi
    done
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '3,8s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  ZIP="${1:-${ROOT}/artifacts/publish/packages/${FOLDER}.zip}"
  local version="${2:-}" sums="${3:-}" name shown listed systems=0
  if ! command -v unzip >/dev/null; then
    case "$(uname -s)" in
      MINGW* | MSYS* | CYGWIN*)
        check_with_powershell "${version}" "${sums}"
        return
        ;;
      *)
        refuse "unzip is needed to read ${ZIP##*/}: install it and run this again"
        return 1
        ;;
    esac
  fi
  # "<bytes> <name>" of each file
  FILES="$(unzip -l "${ZIP}" | awk '$1 ~ /^[0-9]+$/ && NF >= 4 { name = $4; for (i = 5; i <= NF; i++) name = name " " $i; if (name !~ /\/$/) print $1, name }')"
  if [[ -z "${FILES}" ]]; then
    refuse "no files in ${ZIP}"
    return 1
  fi
  while read -r _ name; do
    if [[ "${name}" != "${FOLDER}/"* ]] || ! belongs "${name#"${FOLDER}/"}"; then
      refuse "does not belong in the package: ${name}"
    fi
  done <<< "${FILES}"

  need LICENSE
  need LEIA-ME-README.txt
  need core/vitasharp_libretro.info
  if check_system Windows VitaSharp-Instalador-Windows.exe vitasharp_libretro.dll 'avcodec-[0-9]+\.dll'; then systems=$((systems + 1)); fi
  if check_system Linux VitaSharp-Instalador-Linux vitasharp_libretro.so 'libavcodec\.so\.[0-9]+'; then systems=$((systems + 1)); fi
  if check_system macOS VitaSharp-Instalador-macOS vitasharp_libretro.dylib ''; then systems=$((systems + 1)); fi
  if ((systems == 0)); then
    refuse "no system's core"
  fi

  if [[ -n "${version}" ]]; then
    shown="$(unzip -p "${ZIP}" "${FOLDER}/core/vitasharp_libretro.info" | tr -d '\r' | sed -n 's/^display_version = "\(.*\)"$/\1/p' || true)"
    if [[ "${shown}" != "${version}" ]]; then
      refuse "the core's .info shows version '${shown}', not '${version}'"
    fi
  fi
  if [[ -n "${sums}" ]]; then
    listed="$(tr -d '\r' < "${sums}" | awk -v name="$(basename "${ZIP}")" '$2 == name || $2 == "*" name { print $1 }')"
    if [[ -z "${listed}" || "${listed}" != "$(sum_of "${ZIP}")" ]]; then
      refuse "the zip is not the one in ${sums##*/}"
    fi
  fi
  if ((FAILED == 0)); then
    echo "${FOLDER}.zip: ok (${systems} systems)"
  fi
  return "${FAILED}"
}

main "$@"
