#!/usr/bin/env bash
#
# Keeps this checkout's desktop executable by commit, outside the repository, so a bisection only boots builds.
# Usage: build/keep-build.sh [--rid <rid>] [--keep <n>] [--store <folder>] [--force] [-- <dotnet publish args>]
# Same as build/keep-build.ps1. Requirements, layout and use: docs/notes/kept-builds.md.
#
# Publishes src/VitaSharp.Desktop self-contained, single file, Release, for <rid> (default: this host's) into
# <store>/<full commit hash>/ with a build.txt (commit, rid, UTC time, subject), adds the commit to <store>/kept.txt
# and removes the oldest kept builds past <n> (default 20). <store>: --store, else $VITASHARP_KEPT_BUILDS, else
# VitaSharp/kept-builds in the local application data folder (Windows %LOCALAPPDATA%, Linux $XDG_DATA_HOME or
# ~/.local/share, macOS ~/Library/Application Support): the folder the emulator's STALL line looks in
# (Core.Util.KeptBuilds). A commit already kept is skipped unless --force. The work tree must have no changes to
# tracked files: a kept build is exactly its commit. Run it after each merge on main.

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly PROJECT="src/VitaSharp.Desktop/VitaSharp.Desktop.csproj"
readonly INDEX="kept.txt"

#######################################
# Prints the usage (the header comment).
#######################################
usage() {
  sed -n '3,13s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
}

#######################################
# Prints an error to stderr and exits.
# Arguments:
#   Message.
#######################################
die() {
  echo "keep-build: $*" >&2
  exit 1
}

#######################################
# The runtime identifier of this host (win-x64, linux-arm64, osx-arm64, ...).
#######################################
host_rid() {
  local os arch
  case "$(uname -s)" in
    Linux) os=linux ;;
    Darwin) os=osx ;;
    MINGW* | MSYS* | CYGWIN*) os=win ;;
    *) die "unknown operating system $(uname -s): pass --rid" ;;
  esac
  case "$(uname -m)" in
    x86_64 | amd64) arch=x64 ;;
    aarch64 | arm64) arch=arm64 ;;
    *) die "unknown architecture $(uname -m): pass --rid" ;;
  esac
  echo "${os}-${arch}"
}

#######################################
# The default store: $VITASHARP_KEPT_BUILDS, else VitaSharp/kept-builds in the local application data folder (the
# folder .NET's Environment.SpecialFolder.LocalApplicationData names on each system).
#######################################
default_store() {
  if [[ -n "${VITASHARP_KEPT_BUILDS:-}" ]]; then
    echo "${VITASHARP_KEPT_BUILDS}"
    return
  fi
  local base
  case "$(uname -s)" in
    Darwin) base="${HOME}/Library/Application Support" ;;
    MINGW* | MSYS* | CYGWIN*)
      [[ -n "${LOCALAPPDATA:-}" ]] || die "LOCALAPPDATA is not set: pass --store"
      base="${LOCALAPPDATA}"
      if command -v cygpath > /dev/null; then
        base="$(cygpath -u "${base}")"
      fi
      ;;
    *) base="${XDG_DATA_HOME:-${HOME}/.local/share}" ;;
  esac
  echo "${base}/VitaSharp/kept-builds"
}

#######################################
# Removes the oldest kept builds of the index past the limit (never the one just kept: it is the last line).
# Arguments:
#   Store, limit.
#######################################
prune() {
  local store="$1" limit="$2" count old
  count="$(grep -c . "${store}/${INDEX}" || true)"
  while ((count > limit)); do
    old="$(head -n 1 "${store}/${INDEX}" | cut -d ' ' -f 1)"
    if [[ "${old}" =~ ^[0-9a-f]{40}$ ]]; then
      rm -rf "${store:?}/${old}"
      echo "keep-build: removed ${old}"
    fi
    tail -n +2 "${store}/${INDEX}" > "${store}/${INDEX}.tmp"
    mv "${store}/${INDEX}.tmp" "${store}/${INDEX}"
    count=$((count - 1))
  done
}

main() {
  local rid="" keep=20 store="" force=0
  local -a publish_args=()
  while (($# > 0)); do
    case "$1" in
      -h | --help)
        usage
        return 0
        ;;
      --rid)
        rid="${2:?--rid needs a value}"
        shift
        ;;
      --keep)
        keep="${2:?--keep needs a value}"
        shift
        ;;
      --store)
        store="${2:?--store needs a value}"
        shift
        ;;
      --force) force=1 ;;
      --)
        shift
        publish_args=("$@")
        break
        ;;
      *) die "unknown argument $1 (see --help)" ;;
    esac
    shift
  done
  [[ "${keep}" =~ ^[1-9][0-9]*$ ]] || die "--keep must be a number of at least 1"
  if [[ -z "${rid}" ]]; then
    rid="$(host_rid)"
  fi
  if [[ -z "${store}" ]]; then
    store="$(default_store)"
  fi
  if [[ "${store}" != /* && ! "${store}" =~ ^[A-Za-z]: ]]; then
    store="${PWD}/${store}" # a relative --store is the caller's folder, not the repository's
  fi

  cd "${ROOT}"
  local commit
  commit="$(git rev-parse HEAD)" || die "not a git checkout: ${ROOT}"
  if [[ -n "$(git status --porcelain --untracked-files=no)" ]]; then
    die "the work tree has changes to tracked files: commit or discard them (a kept build is exactly its commit)"
  fi

  local target="${store}/${commit}"
  if [[ -f "${target}/build.txt" && "${force}" -eq 0 ]]; then
    echo "keep-build: ${commit} is already kept in ${target}"
    return 0
  fi

  mkdir -p "${store}"
  local partial="${store}/${commit}.partial"
  rm -rf "${partial:?}"
  echo "keep-build: publishing ${commit} for ${rid}"
  if ! dotnet publish "${PROJECT}" -c Release -r "${rid}" --self-contained true -p:PublishSingleFile=true \
    -o "${partial}" ${publish_args[@]+"${publish_args[@]}"}; then
    rm -rf "${partial:?}"
    die "dotnet publish failed: nothing kept"
  fi
  {
    echo "commit=${commit}"
    echo "rid=${rid}"
    echo "utc=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "subject=$(git log -1 --format=%s)"
  } > "${partial}/build.txt"
  rm -rf "${target:?}"
  mv "${partial}" "${target}"

  touch "${store}/${INDEX}"
  grep -v "^${commit} " "${store}/${INDEX}" > "${store}/${INDEX}.tmp" || true
  mv "${store}/${INDEX}.tmp" "${store}/${INDEX}"
  echo "${commit} $(date -u +%Y-%m-%dT%H:%M:%SZ) ${rid}" >> "${store}/${INDEX}"
  prune "${store}" "${keep}"
  echo "keep-build: kept ${commit} in ${target}"
}

main "$@"
