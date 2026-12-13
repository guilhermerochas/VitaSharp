#!/usr/bin/env bash
#
# Bench of a drawing thread's load on the PC (tests/VitaSharp.TestGame area "bench", docs/notes/testgame-bench.md):
# runs only the test game's bench area headless with --phone-profile (two host cores, VITASHARP_PHONE_AFFINITY), for
# N frames, and prints the drawing thread's frame: guest code x HLE x waits (PERF cycles), HLE calls per frame and the
# top functions, uniform KB per frame and the GC. A/B: two builds (--b=) or one build with another environment
# (--env-b=), runs alternated A B A B, medians. No game data and no phone: the load is synthetic.
# Usage: build/testgame-bench.sh --a=<VitaSharp.Desktop executable or .dll> --vpk=<VitaSharpTest.vpk> [options]
#   (same as build/testgame-bench.ps1, which runs this script through bash)
#   --b=<executable or .dll>  second build (A/B); --env-a=K=V / --env-b=K=V (repeatable): environment of one side
#                             (A/B of a runtime switch on one build: --env-b alone)
#   --runs=N        runs per side, alternated (default 3)
#   --frames=N      measured frames per run (default 600); --warmup=N frames before them (default 60)
#   --present=N     one frame in N is presented (default 16): the others draw off-screen and never wait, so the
#                   thread's time is its cost; 1 = every frame, paced by the display as a game
#   --bench=TEXT    more bench.txt keys, space separated (precomputed= immediate= palette_draws= textures= skin=)
#   --affinity=MASK the host cores of the phone profile (default 0x50)
#   --thread=NAME   the guest thread that draws (default main, the test game's)
#   --phone-log=FILE a phone's last.log (or F8 log): prints the ratio phone/PC of the drawing thread's numbers
#   --phone-thread=NAME the drawing thread in that log (default RenderThread)
#   --out=DIR       output folder (default ${TMPDIR:-/tmp}/vitasharp-testgame-bench/<date>_<time>)
#   --seconds=N     limit of one run (default 600; the test game exits by itself when the bench ends)
# Run it in a heavy-job slot when other work shares the PC: the numbers depend on the host's load.
set -euo pipefail
ulimit -c 0

readonly DEFAULT_PHONE_THREAD="RenderThread"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR

#######################################
# Prints the usage (the header comment of this script).
# Outputs:
#   The usage text to stdout.
#######################################
usage() {
  sed -n '2,/^set -euo pipefail$/{/^#/s/^# \{0,1\}//p;}' "${BASH_SOURCE[0]}"
}

#######################################
# Prints an error and exits.
# Arguments:
#   Message.
#######################################
die() {
  echo "testgame-bench: $*" >&2
  exit 2
}

#######################################
# Runs the bench once.
# Arguments:
#   Side label (A or B), run index, executable or dll, environment (K=V lines).
# Outputs:
#   The run's log path to stdout.
#######################################
run_once() {
  local side="$1" index="$2" desktop="$3" envs="$4"
  local dir="${OUT}/${side}${index}"
  local data="${dir}/data"
  rm -rf "${dir:?}"
  mkdir -p "${data}/fs/ux0/data/VSTEST"
  printf 'bench' >"${data}/fs/ux0/data/VSTEST/only_areas"
  printf 'frames=%s warmup=%s present=%s %s\n' "${FRAMES}" "${WARMUP}" "${PRESENT}" "${BENCH_KEYS}" \
    >"${data}/fs/ux0/data/VSTEST/bench.txt"
  : >"${data}/fs/ux0/data/VSTEST/exit_after_run"
  local -a launcher=("${desktop}")
  if [[ "${desktop}" == *.dll ]]; then
    launcher=(dotnet "${desktop}")
  fi
  local -a env_args=("DOTNET_DbgEnableMiniDump=0" "DOTNET_GCgen0size=0x400000" "VITASHARP_PHASE_PROF=1"
    "VITASHARP_PERF_HLE_TIME=1" "VITASHARP_PHONE_AFFINITY=${AFFINITY}"
    "VITASHARP_WORKER_PROF_FROM=$((WARMUP / PRESENT + 1))")
  local kv
  while IFS= read -r kv; do
    if [[ -n "${kv}" ]]; then
      env_args+=("${kv}")
    fi
  done <<<"${envs}"
  echo "testgame-bench: ${side}${index} $(date +%T)" >&2
  env "${env_args[@]}" "${launcher[@]}" --phone-profile run "${VPK}" --reinstall "--data=${data}" --headless \
    --vulkan "--seconds=${SECONDS_LIMIT}" "--log=${dir}/log.txt" >"${dir}/stdout.txt" 2>&1 \
    || echo "testgame-bench: ${side}${index}: exit $? (${dir}/stdout.txt)" >&2
  if [[ -f "${data}/fs/ux0/data/VSTEST/results.txt" ]]; then
    cp "${data}/fs/ux0/data/VSTEST/results.txt" "${dir}/results.txt"
    if grep -q "$(printf '\tFAIL\t')" "${dir}/results.txt"; then
      echo "testgame-bench: ${side}${index}: the bench FAILED:" >&2
      grep "$(printf '\tFAIL\t')" "${dir}/results.txt" >&2
    fi
  else
    echo "testgame-bench: ${side}${index}: no results.txt (see ${dir}/log.txt)" >&2
  fi
  # the test data folder (the installed VPK) is not needed after the run
  rm -rf "${data:?}"
  echo "${dir}/log.txt"
}

#######################################
# Reads one PC run's log and prints "metric<TAB>value" lines.
# Arguments:
#   Log, drawing thread name.
#######################################
pc_metrics() {
  local log="$1" thread="$2"
  awk -v thread="${thread}" -f "${SCRIPT_DIR}/testgame-bench.awk" -v mode=pc "${log}"
}

#######################################
# Median of each metric over several "metric<TAB>value" files; prints "metric<TAB>median".
# Arguments:
#   Files.
#######################################
medians() {
  awk -F '\t' '
    { key[$1] = 1; n[$1]++; v[$1, n[$1]] = $2 + 0; if (!($1 in order)) { order[$1] = ++count; names[count] = $1 } }
    END {
      for (i = 1; i <= count; i++) {
        k = names[i]
        m = n[k]
        for (a = 1; a <= m; a++) { s[a] = v[k, a] }
        for (a = 1; a <= m; a++) { for (b = a + 1; b <= m; b++) { if (s[b] < s[a]) { t = s[a]; s[a] = s[b]; s[b] = t } } }
        if (m % 2 == 1) { med = s[(m + 1) / 2] } else { med = (s[m / 2] + s[m / 2 + 1]) / 2 }
        printf "%s\t%g\n", k, med
      }
    }' "$@"
}

main() {
  local a_bin="" b_bin="" env_a="" env_b="" runs=3 thread="main" phone_log="" phone_thread="${DEFAULT_PHONE_THREAD}"
  FRAMES=600
  WARMUP=60
  PRESENT=16
  BENCH_KEYS=""
  AFFINITY="0x50"
  SECONDS_LIMIT=600
  VPK=""
  OUT="${TMPDIR:-/tmp}/vitasharp-testgame-bench/$(date +%Y%m%d_%H%M%S)"
  local arg
  for arg in "$@"; do
    case "${arg}" in
      -h | --help)
        usage
        return 0
        ;;
      --a=*) a_bin="${arg#*=}" ;;
      --b=*) b_bin="${arg#*=}" ;;
      --vpk=*) VPK="${arg#*=}" ;;
      --env-a=*) env_a="${env_a}${arg#*=}"$'\n' ;;
      --env-b=*) env_b="${env_b}${arg#*=}"$'\n' ;;
      --runs=*) runs="${arg#*=}" ;;
      --frames=*) FRAMES="${arg#*=}" ;;
      --warmup=*) WARMUP="${arg#*=}" ;;
      --present=*) PRESENT="${arg#*=}" ;;
      --bench=*) BENCH_KEYS="${arg#*=}" ;;
      --affinity=*) AFFINITY="${arg#*=}" ;;
      --thread=*) thread="${arg#*=}" ;;
      --phone-log=*) phone_log="${arg#*=}" ;;
      --phone-thread=*) phone_thread="${arg#*=}" ;;
      --out=*) OUT="${arg#*=}" ;;
      --seconds=*) SECONDS_LIMIT="${arg#*=}" ;;
      *) die "unknown option ${arg} (--help)" ;;
    esac
  done
  [[ -n "${a_bin}" && -n "${VPK}" ]] || die "--a and --vpk are required (--help)"
  [[ -f "${a_bin}" ]] || die "no VitaSharp.Desktop at ${a_bin}"
  [[ -f "${VPK}" ]] || die "no VPK at ${VPK} (tests/VitaSharp.TestGame/build.sh builds it)"
  [[ -z "${b_bin}" || -f "${b_bin}" ]] || die "no VitaSharp.Desktop at ${b_bin}"
  [[ -z "${phone_log}" || -f "${phone_log}" ]] || die "no phone log at ${phone_log}"
  if [[ -z "${b_bin}" && -n "${env_b}" ]]; then
    b_bin="${a_bin}"
  fi
  mkdir -p "${OUT}"
  OUT="$(cd "${OUT}" && pwd)"
  VPK="$(cd "$(dirname "${VPK}")" && pwd)/$(basename "${VPK}")"
  [[ "${PRESENT}" =~ ^[1-9][0-9]*$ ]] || die "--present must be a number >= 1"
  [[ "${FRAMES}" =~ ^[1-9][0-9]*$ && "${WARMUP}" =~ ^[0-9]+$ && "${runs}" =~ ^[1-9][0-9]*$ ]] \
    || die "--frames, --warmup and --runs must be numbers"
  readonly FRAMES WARMUP PRESENT BENCH_KEYS AFFINITY SECONDS_LIMIT VPK OUT

  local -a metrics_a=()
  local -a metrics_b=()
  local i log
  for ((i = 1; i <= runs; i++)); do
    log="$(run_once A "${i}" "${a_bin}" "${env_a}")"
    pc_metrics "${log}" "${thread}" >"${OUT}/A${i}.tsv"
    metrics_a+=("${OUT}/A${i}.tsv")
    if [[ -n "${b_bin}" ]]; then
      log="$(run_once B "${i}" "${b_bin}" "${env_b}")"
      pc_metrics "${log}" "${thread}" >"${OUT}/B${i}.tsv"
      metrics_b+=("${OUT}/B${i}.tsv")
    fi
  done
  medians "${metrics_a[@]}" >"${OUT}/A.tsv"
  if [[ -n "${b_bin}" ]]; then
    medians "${metrics_b[@]}" >"${OUT}/B.tsv"
  fi
  if [[ -n "${phone_log}" ]]; then
    awk -v thread="${phone_thread}" -v mode=phone -f "${SCRIPT_DIR}/testgame-bench.awk" "${phone_log}" \
      >"${OUT}/phone.tsv"
  fi

  local -a tables=("${OUT}/A.tsv")
  if [[ -n "${b_bin}" ]]; then
    tables+=("${OUT}/B.tsv")
  fi
  if [[ -n "${phone_log}" ]]; then
    tables+=("${OUT}/phone.tsv")
  fi
  {
    echo "# testgame-bench $(date '+%Y-%m-%d %H:%M'), ${runs} runs/side, ${FRAMES} frames (+${WARMUP} warm-up)," \
      "1 in ${PRESENT} presented, affinity ${AFFINITY}, thread ${thread}, medians"
    echo "# A ${a_bin} ${env_a//$'\n'/ }"
    if [[ -n "${b_bin}" ]]; then
      echo "# B ${b_bin} ${env_b//$'\n'/ }"
    fi
    awk -F '\t' -v has_b="${b_bin:+1}" -v has_phone="${phone_log:+1}" -v mode=table \
      -f "${SCRIPT_DIR}/testgame-bench.awk" "${tables[@]}"
  } | tee "${OUT}/table.tsv"
  echo "testgame-bench: table in ${OUT}/table.tsv" >&2
}

main "$@"
