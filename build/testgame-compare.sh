#!/usr/bin/env bash
#
# Compares a test game run (tests/VitaSharp.TestGame results.txt) with a recording made on a real PS Vita: the
# console's own results are the expected ones (the pspautotests model), so a divergence is an emulator bug, or a check
# whose assumption the console refutes. Same as build/testgame-compare.ps1.
# Usage: build/testgame-compare.sh <results.txt> <recording.txt>
#        build/testgame-compare.sh --record <console results.txt> <recording.txt> [volatile.txt]
#   compare: a line is compared when both sides have it; the status when both are OK or FAIL (SKIP on either side is
#            not compared), the value too unless the recording has <*> there (<uid> stands for any 8-digit hex
#            number). A line recorded on the console but missing from the run is a divergence; a check the
#            recording does not have (newer than it) is only counted. Exit 0 = no divergence, 1 = divergences.
#   --record: writes a recording from the results.txt a console wrote (ux0:data/VSTEST/results.txt of a complete
#            run): the values that depend on the moment, the host or the console's settings (volatile.txt, by
#            default tests/VitaSharp.TestGame/expected/volatile.txt) become <*>, or get <uid> for kernel object IDs.
# The recordings live in tests/VitaSharp.TestGame/expected/vita-<firmware>.txt; build/testgame-run.sh compares a run
# with each of them. Requirements: bash and awk (Linux, macOS, Git Bash on Windows).

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR
readonly DEFAULT_VOLATILE="${SCRIPT_DIR}/../tests/VitaSharp.TestGame/expected/volatile.txt"

#######################################
# Prints the usage (the header above).
#######################################
usage() {
  sed -n '3,17p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
}

#######################################
# Writes a recording from a console's results.txt.
# Arguments:
#   console results.txt, recording to write, volatile rules.
# Returns:
#   0 when written; 2 when the results are not a complete run.
#######################################
record() {
  local source="$1" recording="$2" volatile="$3"
  if ! grep -q '^# done' "${source}"; then
    echo "testgame-compare: ${source} is not a complete run (no '# done' line)" >&2
    return 2
  fi
  if [[ ! -f "${volatile}" ]]; then
    echo "testgame-compare: no volatile rules at ${volatile}" >&2
    return 2
  fi
  TESTGAME_VOLATILE="${volatile}" awk '
    BEGIN {
      FS = "\t"
      OFS = "\t"
      # the paths come through the environment: awk -v would read the backslashes of a Windows path as escapes
      volatile = ENVIRON["TESTGAME_VOLATILE"]
      rules = 0
      while ((getline line < volatile) > 0) {
        sub(/\r$/, "", line)
        if (line ~ /^#/ || line == "") {
          continue
        }
        split(line, field, "\t")
        rules++
        rule_area[rules] = field[1]
        rule_check[rules] = glob_regex(field[2])
        rule_mode[rules] = field[3]
      }
      print "# VitaSharp test game recording from a real PS Vita (build/testgame-compare.sh --record): area\tcheck\tstatus\tvalue"
      print "# <*> = any value, <uid> = any 8-digit hex number (a kernel object ID)"
    }
    function glob_regex(glob,   out, character, i) {
      out = ""
      for (i = 1; i <= length(glob); i++) {
        character = substr(glob, i, 1)
        if (character == "*") {
          out = out ".*"
        } else if (index("\\^$.[]|()+?{}", character) > 0) {
          out = out "\\" character
        } else {
          out = out character
        }
      }
      return "^" out "$"
    }
    function hide_uids(value,   out, token, first) {
      out = ""
      while (match(value, /0x[0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f]/)) {
        token = substr(value, RSTART, RLENGTH)
        first = substr(token, 3, 1)
        out = out substr(value, 1, RSTART - 1)
        if (index("01234567", first) > 0 && token != "0x00000000") {
          out = out "<uid>"
        } else {
          out = out token
        }
        value = substr(value, RSTART + RLENGTH)
      }
      return out value
    }
    { sub(/\r$/, "") }
    /^# firmware / { print; next }
    /^#/ { next }
    NF >= 3 {
      value = $4
      for (r = 1; r <= rules; r++) {
        if ($1 == rule_area[r] && $2 ~ rule_check[r]) {
          if (rule_mode[r] == "uid") {
            value = hide_uids(value)
          } else {
            value = "<*>"
          }
          break
        }
      }
      print $1, $2, $3, value
    }' "${source}" >"${recording}"
  echo "testgame-compare: wrote ${recording} ($(grep -vc '^#' "${recording}") checks)"
}

#######################################
# Compares a run with a recording.
# Arguments:
#   results.txt of the run, recording.
# Returns:
#   0 without divergences; 1 with divergences.
#######################################
compare() {
  local results="$1" recording="$2"
  TESTGAME_RECORDING="${recording}" TESTGAME_RECORDING_NAME="$(basename "${recording}")" awk '
    BEGIN {
      FS = "\t"
      recording = ENVIRON["TESTGAME_RECORDING"]
      name = ENVIRON["TESTGAME_RECORDING_NAME"]
      HEX = "0x[0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f]"
      recorded = 0
      console_firmware = "unknown"
      while ((getline line < recording) > 0) {
        sub(/\r$/, "", line)
        if (line ~ /^# firmware /) {
          console_firmware = substr(line, 12)
          continue
        }
        if (line ~ /^#/ || line == "") {
          continue
        }
        split(line, field, "\t")
        key = field[1] "\t" field[2]
        if (!(key in expected_status)) {
          recorded++
          order[recorded] = key
        }
        expected_status[key] = field[3]
        expected_value[key] = field[4]
      }
      run_firmware = "unknown"
    }
    function value_regex(value,   out, character) {
      out = ""
      while (length(value) > 0) {
        if (substr(value, 1, 5) == "<uid>") {
          out = out HEX
          value = substr(value, 6)
        } else if (substr(value, 1, 3) == "<*>") {
          out = out ".*"
          value = substr(value, 4)
        } else {
          character = substr(value, 1, 1)
          if (index("\\^$.[]|()*+?{}", character) > 0) {
            out = out "\\" character
          } else {
            out = out character
          }
          value = substr(value, 2)
        }
      }
      return "^" out "$"
    }
    function decided(status) {
      return status == "OK" || status == "FAIL"
    }
    { sub(/\r$/, "") }
    /^# firmware / { run_firmware = substr($0, 12); next }
    /^#/ { next }
    NF >= 3 {
      key = $1 "\t" $2
      seen[key] = 1
      if (!(key in expected_status)) {
        not_recorded++
        next
      }
      if (!decided(expected_status[key]) || !decided($3)) {
        not_compared++
        next
      }
      compared++
      if (expected_status[key] != $3) {
        printf "testgame-compare: DIVERGE %s %s: status on the console %s, here %s (console \"%s\", here \"%s\")\n", $1, $2, expected_status[key], $3, expected_value[key], $4
        diverged++
        next
      }
      if (expected_value[key] == "<*>") {
        next
      }
      if ($4 !~ value_regex(expected_value[key])) {
        printf "testgame-compare: DIVERGE %s %s: value on the console \"%s\", here \"%s\"\n", $1, $2, expected_value[key], $4
        diverged++
      }
    }
    END {
      for (i = 1; i <= recorded; i++) {
        if (!(order[i] in seen)) {
          split(order[i], field, "\t")
          printf "testgame-compare: MISSING %s %s: recorded on the console, not in this run\n", field[1], field[2]
          missing++
        }
      }
      printf "testgame-compare: %s (console firmware %s, this run %s): %d compared, %d diverged, %d missing, %d not compared (SKIP), %d not recorded\n", name, console_firmware, run_firmware, compared, diverged, missing, not_compared, not_recorded
      if (diverged + missing > 0) {
        printf "testgame-compare: %d divergences from the console\n", diverged + missing
        exit 1
      }
      print "testgame-compare: ok"
    }' "${results}"
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    usage
    return 0
  fi
  if [[ "${1:-}" == "--record" ]]; then
    if [[ $# -lt 3 ]]; then
      usage >&2
      return 2
    fi
    if [[ ! -f "$2" ]]; then
      echo "testgame-compare: no results at $2" >&2
      return 2
    fi
    record "$2" "$3" "${4:-${DEFAULT_VOLATILE}}"
    return
  fi
  if [[ $# -lt 2 ]]; then
    usage >&2
    return 2
  fi
  local file
  for file in "$1" "$2"; do
    if [[ ! -f "${file}" ]]; then
      echo "testgame-compare: no file at ${file}" >&2
      return 2
    fi
  done
  compare "$1" "$2"
}

main "$@"
