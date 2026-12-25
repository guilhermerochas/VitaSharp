#!/usr/bin/env bash
#
# Runs the firmware's own Content Manager (NPXS10026, the shell and libmtp) against the test suite's scripted PC, on
# 127.0.0.1 only and without a window: search, pair, copy the test game with its save to the PC, list it, copy it back.
# With "backup" it makes a system backup instead, lists it, deletes it and restores it, all in the copied data.
# After each step it prints the first refused call or function with no implementation. Same as
# build/content-manager-run.ps1.
# Usage: build/content-manager-run.sh <data folder> <VitaSharpTest.vpk> <new output folder> [backup]
#   data folder: a VitaSharp data folder with the firmware installed; only read, its firmware is copied.
#   output folder: gets report.txt (the steps), vitasharp.log, shots/, the PC's files (pc/) and the copied data.
# The build comes first; the run itself ends in at most 10 minutes and stops only the emulator it started.
# Requirements: the .NET SDK, a Vulkan device, an OCR (docs/notes/screens.md), port 9309 free (QCMA closed) and port 999.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR
readonly COPY_TEST='ContentManagerRealRun.TheContentManagerCopies'
readonly BACKUP_TEST='ContentManagerRealRun.TheContentManagerBacksUp'

#######################################
# Prints the usage (the header above).
#######################################
usage() {
  sed -n '3,13p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    usage
    return 0
  fi
  if [[ $# -lt 3 || $# -gt 4 || "${4:-backup}" != "backup" ]]; then
    usage >&2
    return 2
  fi
  local data="$1" vpk="$2" out="$3" test_name="${COPY_TEST}"
  if [[ $# -eq 4 ]]; then
    test_name="${BACKUP_TEST}"
  fi
  if [[ ! -d "${data}/fs/vs0" ]]; then
    echo "content-manager-run: no firmware in ${data} (fs/vs0)" >&2
    return 2
  fi
  if [[ ! -f "${vpk}" ]]; then
    echo "content-manager-run: no VPK at ${vpk} (build it with tests/VitaSharp.TestGame/build.sh)" >&2
    return 2
  fi
  if [[ -e "${out}" ]]; then
    echo "content-manager-run: ${out} exists: give a new folder" >&2
    return 2
  fi
  mkdir -p "${out}"
  data="$(cd "${data}" && pwd)"
  vpk="$(cd "$(dirname "${vpk}")" && pwd)/$(basename "${vpk}")"
  out="$(cd "${out}" && pwd)"
  local status=0
  VITASHARP_TEST_INSTALLED_DATA="${data}" VITASHARP_TESTGAME_VPK="${vpk}" VITASHARP_TEST_CONTENT_MANAGER_RUN="${out}" \
    DOTNET_DbgEnableMiniDump=0 dotnet test "${SCRIPT_DIR}/../tests/VitaSharp.Tests" -c Release \
    -m:2 -p:UseSharedCompilation=false -p:VitaSharpFastBuild=true -o "${out}/bin" --filter "FullyQualifiedName~${test_name}" \
    >"${out}/test.log" 2>&1 || status=$?
  if [[ ! -f "${out}/report.txt" ]]; then
    echo "content-manager-run: the run did not start:" >&2
    tail -n 30 "${out}/test.log" >&2
    return 1
  fi
  cat "${out}/report.txt"
  if [[ "${status}" -ne 0 ]]; then
    echo "content-manager-run: stopped before the end (log ${out}/vitasharp.log, screens ${out}/shots)" >&2
    return 1
  fi
  echo "content-manager-run: ok"
}

main "$@"
