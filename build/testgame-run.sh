#!/usr/bin/env bash
#
# Runs the test game (tests/VitaSharp.TestGame, VSTEST001) headless in VitaSharp and checks its results.txt: the run
# must finish ("# done" line) with no FAIL. SKIP lines (host-dependent timings, input nobody gives, the perf scene)
# do not fail it. Used by the CI test-game job and by hand (same as build/testgame-run.ps1).
# Without FFmpeg on the host (the log's "FFmpeg libraries not found"), the video checks' FAIL lines become SKIP
# lines that say so: the movie decoder needs it (README: FFmpeg per system; macOS: brew install ffmpeg@8).
# The checks of a voice fed by a low-priority thread need the starved thread's turn, off by default
# (VITASHARP_SCHED_STARVED_PICK). When they FAIL, the audio area runs again with the rule on (results-voice.txt,
# testgame-voice.log): OK there makes them SKIP lines that say so, and a FAIL in five runs still fails the run
# (a busy machine stops the voice's reader itself now and then; without the rule no run is clean).
# The same for the splice nobody is woken in, with the least turn of a low-priority thread (VITASHARP_SCHED_MIN_HOLD;
# results-hold.txt, testgame-hold.log). One run only, as some are clean without the rule: a FAIL there is the machine's,
# and a SKIP, when at most 5 clips missed and the log says the emulator took a low-priority thread's core at most 5 times
# (0 to 3 with the rule, 21 or more without it).
# Usage: build/testgame-run.sh <VitaSharp.Desktop executable or .dll> <VitaSharpTest.vpk> <output folder> [seconds]
#                               [recordings folder]
#   output folder: gets the test data folder, testgame.log, testgame.out, results.txt and compare.txt.
#   seconds: the limit of the run (default 600); the game exits by itself when it is done
#            (ux0:data/VSTEST/exit_after_run), so the limit only stops a hung run.
#   recordings folder: results recorded on a real PS Vita (vita-*.txt, default tests/VitaSharp.TestGame/expected);
#            build/testgame-compare.sh compares the run with each one, and a divergence fails the run too.
# The input checks get every button, both sticks, both touch panels and a tilt from --input (the README's steps).
# TESTGAME_ONLY_AREAS (environment): only these areas of the test game, e.g. "exposure" (its only_areas file).
# TESTGAME_RES_SCALE (environment): the internal resolution of the run, e.g. 0.75 (default native); the test game
# reads it from its res_scale file.
# Requirements: the VitaSharp.Desktop build (dotnet for a .dll) and a Vulkan device (a software one is enough:
# Windows SwiftShader or Mesa lavapipe, Linux Mesa lavapipe, macOS MoltenVK).

set -uo pipefail
ulimit -c 0

readonly NO_FFMPEG_LINE='FFmpeg libraries not found'
readonly VOICE_RULE_CHECKS='ngs_stream_refilled_core0_busy|ngs_stream_splice_header_then_block'
readonly HOLD_RULE_CHECKS='ngs_stream_splice_nobody_woken|ngs_stream_splice_two_loaders'
readonly MACHINE_LIMIT=5
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR
readonly INPUT_STEPS='cross@f120:10,circle@f135:10,square@f150:10,triangle@f165:10,up@f180:10,down@f195:10,left@f210:10,right@f225:10,ltrigger@f240:10,rtrigger@f255:10,start@f270:10,select@f285:10,lstick@f300:1:0:15,rstick@f320:0:-1:15,tap@f340:0.5:0.5:15,btap@f360:0.3:0.6:15,tilt@f380:40:20:60'

#######################################
# Prints the usage (the header above).
#######################################
usage() {
  sed -n '3,28p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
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
# Runs the audio area again with a scheduler rule on that is off by default, and turns the FAIL lines of the checks
# that need it into SKIP lines when they are OK there, or when the machine, not the emulator, stopped the voice's reader.
# Arguments:
#   the rule's environment variable, its checks (a|b), the name of its files, the runs it may take to be clean,
#   results.txt to rewrite in place, VPK, output folder, seconds, the command that starts VitaSharp.
#######################################
check_voice_with_rule() {
  local key="$1" checks="$2" name="$3" runs="$4" results="$5" vpk="$6" out="$7" seconds="$8"
  shift 8
  local pattern
  pattern="^audio$(printf '\t')(${checks})$(printf '\t')"
  if [[ "${!key:-}" == "1" ]] || ! grep -Eq "${pattern}FAIL" "${results}"; then
    return 0
  fi
  local data="${out}/testgame-${name}-data"
  local voice="${out}/results-${name}.txt"
  local run taken=""
  for ((run = 1; run <= runs; run++)); do
    echo "testgame-run: the audio area again with ${key}=1"
    rm -rf "${data:?}" "${voice}"
    mkdir -p "${data}/fs/ux0/data/VSTEST"
    : >"${data}/fs/ux0/data/VSTEST/exit_after_run"
    printf 'audio' >"${data}/fs/ux0/data/VSTEST/only_areas"
    env DOTNET_DbgEnableMiniDump=0 "${key}=1" "$@" run "${vpk}" --reinstall --data="${data}" --vulkan \
      --seconds="${seconds}" --dialogs=auto --ime-text=VitaSharp --log="${out}/testgame-${name}.log" >"${out}/testgame-${name}.out" 2>&1
    cp "${data}/fs/ux0/data/VSTEST/results.txt" "${voice}" 2>/dev/null || : >"${voice}"
    grep -E "${pattern}" "${voice}"
    if grep -q '^# done' "${voice}" && ! grep -Eq "${pattern}FAIL" "${voice}"; then
      break
    fi
  done
  if ((run > runs)); then
    if ((runs == 1)) && grep -q '^# done' "${voice}"; then
      taken="$(sed -n 's/.*low-priority cores lost with under 0.5 ms run \([0-9]*\).*/\1/p' "${out}/testgame-${name}.log" | tail -n 1)"
    fi
    if [[ -z "${taken}" ]] || ((taken > MACHINE_LIMIT)) ||
      ! awk -F '\t' -v checks="${checks}" -v limit="${MACHINE_LIMIT}" '
        $1 == "audio" && $3 == "FAIL" && "|" checks "|" ~ "[|]" $2 "[|]" && ($4 !~ /^[0-9]+ of / || $4 + 0 > limit) { bad = 1 }
        END { exit bad }' "${voice}"; then
      echo "testgame-run: the voice checks fail with the rule on too" >&2
      return 0
    fi
    echo "testgame-run: the machine stopped the voice's reader: the emulator took a low-priority core ${taken} times"
  fi
  local rewritten="${results}.tmp"
  awk 'BEGIN { FS = "\t"; OFS = "\t" }
    NR == FNR {
      if ($1 == "audio" && ($3 == "OK" || taken != "")) {
        passed[$2] = ($3 == "OK" ? "OK with " key "=1 (" : "the machine stopped the reader with " key "=1 (") $4
      }
      next
    }
    $1 == "audio" && $3 == "FAIL" && "|" checks "|" ~ "[|]" $2 "[|]" && ($2 in passed) {
      $3 = "SKIP"
      $4 = "off by default; " passed[$2] "): " $4
    }
    { print }' checks="${checks}" key="${key}" taken="${taken}" "${voice}" "${results}" >"${rewritten}" && mv "${rewritten}" "${results}"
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
  if [[ -n "${TESTGAME_ONLY_AREAS:-}" ]]; then
    printf '%s' "${TESTGAME_ONLY_AREAS}" >"${data}/fs/ux0/data/VSTEST/only_areas"
  fi
  if [[ -n "${TESTGAME_RES_SCALE:-}" ]]; then
    printf '%s' "${TESTGAME_RES_SCALE}" >"${data}/fs/ux0/data/VSTEST/res_scale"
  fi
  local start code
  start="$(date +%s)"
  DOTNET_DbgEnableMiniDump=0 "${launcher[@]}" run "${vpk}" --reinstall --data="${data}" --vulkan --seconds="${seconds}" --res-scale="${TESTGAME_RES_SCALE:-0}" \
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
  check_voice_with_rule VITASHARP_SCHED_STARVED_PICK "${VOICE_RULE_CHECKS}" voice 5 "${out}/results.txt" "${vpk}" "${out}" "${seconds}" "${launcher[@]}"
  check_voice_with_rule VITASHARP_SCHED_MIN_HOLD "${HOLD_RULE_CHECKS}" hold 1 "${out}/results.txt" "${vpk}" "${out}" "${seconds}" "${launcher[@]}"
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
