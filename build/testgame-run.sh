#!/usr/bin/env bash
#
# Runs the test game (tests/VitaSharp.TestGame, VSTEST001) headless in VitaSharp and checks its results.txt: the run
# must finish ("# done" line) with no FAIL. SKIP lines (host-dependent timings, input nobody gives, the perf scene)
# do not fail it. Used by the CI test-game job and by hand (same as build/testgame-run.ps1).
# Without FFmpeg on the host (the log's "FFmpeg libraries not found"), the video checks' FAIL lines become SKIP
# lines that say so: the movie decoder needs it (README: FFmpeg per system; macOS: brew install ffmpeg@8).
# Usage: build/testgame-run.sh <VitaSharp.Desktop executable or .dll> <VitaSharpTest.vpk> <output folder> [seconds]
#                               [recordings folder]
#   output folder: gets the test data folder, testgame.log, testgame.out, results.txt and compare.txt.
#   seconds: the limit of the run (default 600); the game exits by itself when it is done
#            (ux0:data/VSTEST/exit_after_run), so the limit only stops a hung run.
#   recordings folder: results recorded on a real PS Vita (vita-*.txt, default tests/VitaSharp.TestGame/expected);
#            build/testgame-compare.sh compares the run with each one, and a divergence fails the run too.
# The input checks get every button, both sticks, both touch panels and a tilt from --input (the README's steps).
# Requirements: the VitaSharp.Desktop build (dotnet for a .dll) and a Vulkan device (a software one is enough:
# Windows SwiftShader or Mesa lavapipe, Linux Mesa lavapipe, macOS MoltenVK).

set -uo pipefail
ulimit -c 0

readonly NO_FFMPEG_LINE='FFmpeg libraries not found'
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR
readonly INPUT_STEPS='cross@f60:10,circle@f75:10,square@f90:10,triangle@f105:10,up@f120:10,down@f135:10,left@f150:10,right@f165:10,ltrigger@f180:10,rtrigger@f195:10,start@f210:10,select@f225:10,lstick@f240:1:0:15,rstick@f260:0:-1:15,tap@f280:0.5:0.5:15,btap@f300:0.3:0.6:15,tilt@f320:40:20:60'

#######################################
# Prints the usage (the header above).
#######################################
usage() {
  sed -n '3,17p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

#######################################
# Turns the video checks' FAIL lines into SKIP lines (the host has no FFmpeg).
# Arguments:
#   results.txt to rewrite in place.
#######################################
skip_video_without_ffmpeg() {
  local results="$1"
  local rewritten="${results}.tmp"
  awk 'BEGIN { FS = "\t"; OFS = "\t" }
    $1 == "video" && $3 == "FAIL" {
      $3 = "SKIP"
      $4 = "no FFmpeg on this host (the movie decoder needs it; README: FFmpeg per system): " $4
    }
    { print }' "${results}" >"${rewritten}" && mv "${rewritten}" "${results}"
}

#######################################
# Compares the run with every recording from a real console (build/testgame-compare.sh).
# Arguments:
#   results.txt of the run, recordings folder, compare.txt to write.
# Returns:
#   0 without divergences (or without recordings); 1 otherwise.
#######################################
compare_with_console() {
  local results="$1" recordings="$2" report="$3"
  local recording status=0 found=0
  : >"${report}"
  for recording in "${recordings}"/vita-*.txt; do
    if [[ ! -f "${recording}" ]]; then
      continue
    fi
    found=1
    if ! bash "${SCRIPT_DIR}/testgame-compare.sh" "${results}" "${recording}" >>"${report}" 2>&1; then
      status=1
    fi
  done
  if ((found == 0)); then
    echo "testgame-run: no results recorded on a real PS Vita in ${recordings} (vita-*.txt): only the checks' own contract decides" | tee "${report}"
    return 0
  fi
  cat "${report}"
  return "${status}"
}

#######################################
# Runs the game and checks the results.
# Arguments:
#   Desktop executable or dll, VPK, output folder, seconds, recordings folder.
# Returns:
#   0 when the run finished without FAIL; 1 otherwise.
#######################################
run_testgame() {
  local desktop="$1" vpk="$2" out="$3" seconds="$4" recordings="$5"
  local data="${out}/testgame-data"
  # the input window's steps, in presented frames after the automatic dialogs (tests/VitaSharp.TestGame/README.md)
  local input="${INPUT_STEPS}"
  local results="${data}/fs/ux0/data/VSTEST/results.txt"
  local -a launcher=("${desktop}")
  if [[ "${desktop}" == *.dll ]]; then
    launcher=(dotnet "${desktop}")
  fi
  rm -rf "${data:?}"
  mkdir -p "${data}/fs/ux0/data/VSTEST"
  : >"${data}/fs/ux0/data/VSTEST/exit_after_run"
  local start code
  start="$(date +%s)"
  DOTNET_DbgEnableMiniDump=0 "${launcher[@]}" run "${vpk}" --reinstall --data="${data}" --vulkan --seconds="${seconds}" \
    --dialogs=auto --ime-text=VitaSharp --input="${input}" --log="${out}/testgame.log" >"${out}/testgame.out" 2>&1
  code=$?
  echo "testgame-run: VitaSharp exit ${code} after $(($(date +%s) - start)) s (log ${out}/testgame.log)"
  if [[ ! -f "${results}" ]]; then
    echo "testgame-run: no results.txt; the last lines of the log:" >&2
    tail -n 40 "${out}/testgame.log" >&2 2>/dev/null || tail -n 40 "${out}/testgame.out" >&2
    return 1
  fi
  cp "${results}" "${out}/results.txt"
  if grep -q "${NO_FFMPEG_LINE}" "${out}/testgame.log" 2>/dev/null; then
    echo "testgame-run: no FFmpeg on this host: the video checks are skipped (README: FFmpeg per system)" >&2
    skip_video_without_ffmpeg "${out}/results.txt"
  fi
  local failures
  failures="$(grep -c "$(printf '\tFAIL\t')" "${out}/results.txt" || true)"
  if [[ "${failures}" -gt 0 ]]; then
    echo "testgame-run: ${failures} FAIL:" >&2
    grep "$(printf '\tFAIL\t')" "${out}/results.txt" >&2
  fi
  if ! grep '^# done' "${out}/results.txt"; then
    echo "testgame-run: the run did not finish (no '# done' line); the last results:" >&2
    tail -n 10 "${out}/results.txt" >&2
    return 1
  fi
  local diverged=0
  if ! compare_with_console "${out}/results.txt" "${recordings}" "${out}/compare.txt"; then
    diverged=1
  fi
  if [[ "${failures}" -gt 0 || "${diverged}" -ne 0 ]]; then
    return 1
  fi
  echo "testgame-run: ok"
  return 0
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    usage
    return 0
  fi
  if [[ $# -lt 3 ]]; then
    usage >&2
    return 2
  fi
  local desktop="$1" vpk="$2" out="$3" seconds="${4:-600}"
  local recordings="${5:-${SCRIPT_DIR}/../tests/VitaSharp.TestGame/expected}"
  if [[ ! -f "${desktop}" ]]; then
    echo "testgame-run: no VitaSharp.Desktop at ${desktop}" >&2
    return 2
  fi
  if [[ ! -f "${vpk}" ]]; then
    echo "testgame-run: no VPK at ${vpk} (build it with tests/VitaSharp.TestGame/build.sh)" >&2
    return 2
  fi
  mkdir -p "${out}"
  out="$(cd "${out}" && pwd)"
  run_testgame "${desktop}" "${vpk}" "${out}" "${seconds}" "${recordings}"
}

main "$@"
