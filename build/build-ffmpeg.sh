#!/usr/bin/env bash
#
# Builds FFmpeg as static libraries, which the libretro core has inside itself (build/FFmpegInside.targets), into
# third_party/ffmpeg-static/<version>/<RID>/ (not committed): every decoder, demuxer and parser of FFmpeg's own, without the
# ones that need another library, and without encoders, filters, devices and network (build/ffmpeg-options.txt). LGPL 2.1 or later.
# The source is ffmpeg.org's, of the version in build/FFmpeg.Common.props; its signature was checked with FFmpeg's release key
# (FCF986EA15E6E293A5644F10B4322F04D67658D8) when the hash was written here.
# Needs curl, tar, xz, make, a C compiler and, on x86-64, nasm. JOBS=<n> sets the parallel compiles (default 2), WORK=<folder>
# where it builds. Usage: build/build-ffmpeg.sh [more options for FFmpeg's configure]
# Windows: build/build-ffmpeg.ps1, which runs this file with the MSVC compiler.

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly VERSION='8.1.3'
readonly URL="https://ffmpeg.org/releases/ffmpeg-${VERSION}.tar.xz"
readonly SOURCE_HASH='7138d28c96d9d3e3af4ee3d8cad72741f8ffb40da90c1112235dea3ecd3178a3'
readonly LIBRARIES=(avformat avcodec swresample avutil)

#######################################
# The .NET runtime identifier of this machine.
# Outputs:
#   linux-x64, osx-arm64, win-x64... to stdout.
#######################################
runtime_identifier() {
  local system=linux
  local machine=x64
  case "$(uname -s)" in
    Darwin) system=osx ;;
    MINGW* | MSYS* | CYGWIN*) system=win ;;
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
    sed -n '3,12s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  local rid work out
  rid="$(runtime_identifier)"
  work="${WORK:-${ROOT}/third_party/ffmpeg-static/.download}/ffmpeg"
  out="${ROOT}/third_party/ffmpeg-static/${VERSION}/${rid}"
  local prefix=lib suffix=.a
  local -a options=()
  case "${rid}" in
    win-*)
      prefix=''
      suffix=.lib
      options+=(--toolchain=msvc --enable-d3d11va)
      ;;
    osx-*)
      export MACOSX_DEPLOYMENT_TARGET=12.0 # Native AOT's own
      options+=(--enable-videotoolbox)
      ;;
  esac
  local option
  while IFS= read -r option || [[ -n "${option}" ]]; do
    option="${option%$'\r'}"
    if [[ -n "${option}" ]]; then
      options+=("${option}")
    fi
  done <"${ROOT}/build/ffmpeg-options.txt"

  rm -rf "${work:?}" "${out:?}" "${out:?}.new"
  mkdir -p "${work}"
  local archive="${work}/ffmpeg.tar.xz"
  curl -fsSL --retry 3 -o "${archive}" "${URL}"
  local hash
  hash="$(sha256_of "${archive}")"
  if [[ "${hash}" != "${SOURCE_HASH}" ]]; then
    echo "${URL} has SHA-256 ${hash}, not ${SOURCE_HASH}" >&2
    rm -rf "${work:?}"
    return 1
  fi
  tar -xJf "${archive}" -C "${work}"

  cd "${work}/ffmpeg-${VERSION}"
  if ! ./configure "${options[@]}" "$@"; then
    tail -n 60 ffbuild/config.log >&2 || true
    return 1
  fi
  make -j "${JOBS:-2}"

  # the folder appears complete or not at all: what is there goes into the core
  local library
  mkdir -p "${out}.new"
  for library in "${LIBRARIES[@]}"; do
    cp "lib${library}/${prefix}${library}${suffix}" "${out}.new/"
  done
  mv "${out}.new" "${out}"
  cd "${ROOT}"
  rm -rf "${work:?}"
  ls -l "${out}"
}

main "$@"
