#!/usr/bin/env bash
#
# Builds libclrgc.so, the standalone segments GC of dotnet/runtime (MIT), for the Android app's GC variant
# -p:VitaSharpGcVariant=clrgc (docs/android/README.md, "GC variants"), arm64-v8a only, into
# third_party/android-clrgc/libs/arm64-v8a/ (not committed). The GC must come from the same runtime release as the
# Native AOT pack the app links (GC_VersionInfo checks the interface version): dotnet/runtime tag v10.0.9 for the
# microsoft.netcore.app.runtime.nativeaot.android-arm64 10.0.9 pack. The sources are fetched once (sparse, shallow)
# into WORK and built with the runtime's own script (src/coreclr/build-runtime.sh -os android, target clrgc only;
# clrgcexp is the regions GC, not this one). The runtime's CMake turns the standalone GC off for Android hosts
# (src/coreclr/CMakeLists.txt: FEATURE_STANDALONE_GC 0 for iOS/tvOS/browser/Android); only the Android part of that
# condition is lifted, nothing else changes (the GC sources are the ones the Android Native AOT runtime compiles).
# Runs on a Linux or macOS host (the coreclr build is Unix-only; Windows: build/build-android-clrgc.ps1 runs this
# script in WSL). Needs git, python3, cmake 3.20+, ninja or make, and a Linux or macOS Android NDK r27+ in
# ANDROID_NDK_ROOT (or ANDROID_NDK_HOME).
# WORK: source and build folder (default third_party/android-clrgc/src; about 0.5 GB while building, the build's
# intermediates are deleted at the end). JOBS: parallel compiles (default 2).
# Usage: build/build-android-clrgc.sh   (same as build/build-android-clrgc.ps1)

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly REPO="https://github.com/dotnet/runtime"
readonly TAG="v10.0.9"
readonly COMMIT="5eaa18a9f3398d54ba9b8c0974d88171663be892"

#######################################
# A shallow, sparse checkout of the runtime's native build (eng, src/coreclr, src/native) at the pinned commit;
# nothing when it is already there.
# Arguments:
#   Folder.
#######################################
fetch() {
  local dir="$1"
  if [[ "$(git -C "${dir}" rev-parse HEAD 2>/dev/null || true)" == "${COMMIT}" ]]; then
    return 0
  fi
  rm -rf "${dir}"
  mkdir -p "${dir}"
  git -C "${dir}" init -q
  git -C "${dir}" sparse-checkout set eng src/coreclr src/native
  git -C "${dir}" fetch -q --depth 1 --filter=blob:none "${REPO}" "refs/tags/${TAG}"
  git -C "${dir}" -c advice.detachedHead=false checkout -q FETCH_HEAD
  if [[ "$(git -C "${dir}" rev-parse HEAD)" != "${COMMIT}" ]]; then
    echo "${TAG} is not ${COMMIT} any more" >&2
    return 1
  fi
}

#######################################
# Lifts the Android host from the runtime's "no standalone GC" condition (idempotent; fails when the line changed).
# Arguments:
#   src/coreclr/CMakeLists.txt of the checkout.
#######################################
allow_android_standalone_gc() {
  local cmake="$1"
  local guarded=' OR CLR_CMAKE_HOST_BROWSER OR CLR_CMAKE_HOST_ANDROID)'
  if grep -q -F "${guarded}" "${cmake}"; then
    sed -i.bak 's/ OR CLR_CMAKE_HOST_BROWSER OR CLR_CMAKE_HOST_ANDROID)$/ OR CLR_CMAKE_HOST_BROWSER)/' "${cmake}"
    rm -f "${cmake}.bak"
  fi
  if grep -q -F "${guarded}" "${cmake}" || ! grep -q -F 'OR CLR_CMAKE_HOST_BROWSER)' "${cmake}"; then
    echo "${cmake}: the standalone GC condition is not the expected one" >&2
    return 1
  fi
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '3,17s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  local ndk="${ANDROID_NDK_ROOT:-${ANDROID_NDK_HOME:-}}"
  if [[ -z "${ndk}" || ! -f "${ndk}/build/cmake/android.toolchain.cmake" ]]; then
    echo 'Android NDK not found: set ANDROID_NDK_ROOT to a Linux or macOS NDK r27+' >&2
    return 1
  fi
  local jobs="${JOBS:-2}"
  local out="${ROOT}/third_party/android-clrgc"
  local src="${WORK:-${out}/src}"

  fetch "${src}"
  allow_android_standalone_gc "${src}/src/coreclr/CMakeLists.txt"
  echo "NDK: ${ndk}"
  local -a generator=()
  if command -v ninja > /dev/null 2>&1; then
    generator=(-ninja)
  fi
  ANDROID_NDK_ROOT="${ndk}" "${src}/src/coreclr/build-runtime.sh" -arm64 -os android -release \
    ${generator[@]+"${generator[@]}"} -numproc "${jobs}" -component clrgc

  local built="${src}/artifacts/obj/coreclr/android.arm64.Release/gc/libclrgc.so"
  if [[ ! -f "${built}" ]]; then
    built="$(find "${src}/artifacts" -name libclrgc.so -type f | head -n 1)"
  fi
  if [[ -z "${built}" || ! -f "${built}" ]]; then
    echo "libclrgc.so was not built" >&2
    return 1
  fi
  mkdir -p "${out}/libs/arm64-v8a"
  cp "${built}" "${out}/libs/arm64-v8a/libclrgc.so"
  printf '%s %s\n' "${TAG}" "${COMMIT}" > "${out}/libs/arm64-v8a/libclrgc.version"
  rm -rf "${src}/artifacts/obj"
  ls -l "${out}/libs/arm64-v8a/libclrgc.so"
}

main "$@"
