#!/usr/bin/env bash
#
# Code coverage of the test suite: runs tests/VitaSharp.Tests (Category!=Slow, without the Timing tests that the
# instrumentation slows below their floors) with the coverlet collector and turns the Cobertura output into an HTML
# report plus Markdown/text summaries with ReportGenerator.
# Usage: build/coverage.sh [output folder] [--merge=<folder>] [--gate]   (same as build/coverage.ps1)
#   output folder: where the raw results and the report go; default a temp folder (report in <out>/report).
#   One part of the suite: with VITASHARP_TEST_SHARD=i/n the run also leaves <out>/parts/coverage-part-i-of-n.cobertura.xml
#   and .txt (its tests and assemblies). --merge=<folder> runs no test: it adds up the parts in the folder and makes the
#   report of the whole suite. It fails with exit 5 unless parts 0 to n-1 are all there, each with tests and assemblies.
#   An empty measurement (Summary.txt with "Assemblies: 0") fails with exit 4, gate or not.
#   --gate: fail (exit 3) when the overall line coverage or an assembly's is below its minimum in build/coverage-gate.txt
#           (the CI coverage job). Raise the minimums when a measurement passes them; never lower them.
#   env: REPORTGENERATOR (a reportgenerator executable to use; otherwise installed with --tool-path under <out>/tools).
# Measured: the src projects the test project references (Core, Gxm.Shader, Mobile.Core, Renderer.Vulkan, Desktop), without the
# code third-party source generators write (System.Text.Json, LibraryImport). Android needs its workload and is not
# built by the tests, so it is not in the report. The renderer's tests need a software Vulkan device
# (Windows: Mesa lavapipe in %LOCALAPPDATA%\VitaSharpTools\mesa, else SwiftShader from Edge/Chrome;
# Linux: Mesa lavapipe; macOS: MoltenVK) and are skipped without one (tests/VitaSharp.Tests/SoftwareVulkan.cs).

set -uo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT

#######################################
# Runs the suite with the coverlet collector.
# Arguments:
#   Results folder.
# Returns:
#   The dotnet test exit code.
#######################################
run_tests() {
  local collector='DataCollectionRunSettings.DataCollectors.DataCollector.Configuration'
  # Release maps the repository folder to /_/ in the PDBs (Directory.Build.targets) and coverlet drops every module whose
  # sources it cannot find ("Assemblies: 0"), so this build keeps the real paths: an empty global PathMap wins over the
  # one of the targets file. PdbPathTests, which reads the PDB paths of the build, is skipped by this variable.
  export VITASHARP_COVERAGE=1
  dotnet test "${ROOT}/tests/VitaSharp.Tests" -c Release --filter 'Category!=Slow&Category!=Timing' -m:2 \
    -p:UseSharedCompilation=false -p:PathMap= -nr:false --disable-build-servers --blame-hang-timeout 10m \
    --collect:'XPlat Code Coverage' --logger 'trx;LogFileName=coverage.trx' --results-directory "$1" \
    -- RunConfiguration.MaxCpuCount=2 \
    "${collector}.Format=cobertura" \
    "${collector}.Include=[VitaSharp.*]*" \
    "${collector}.Exclude=[VitaSharp.Tests]*" \
    "${collector}.ExcludeByFile=**/System.Text.Json.SourceGeneration/**/*.cs,**/Microsoft.Interop.LibraryImportGenerator/**/*.cs"
}

#######################################
# A measured value of the summary: "Line coverage: 60.1%" (Overall) or the assembly line "VitaSharp.Core   66.1%".
# Arguments:
#   Summary file, "Overall" or an assembly name.
# Outputs:
#   The percentage to stdout (empty when not measured).
#######################################
measured() {
  local summary="$1" name="$2"
  if [[ "${name}" == "Overall" ]]; then
    sed -nE 's/^ *Line coverage: *([0-9.]+)%.*/\1/p' "${summary}" | head -n 1
  else
    sed -nE "s/^$(printf '%s' "${name}" | sed 's/\./\\./g') +([0-9.]+)%$/\1/p" "${summary}" | head -n 1
  fi
}

#######################################
# Compares the summary with the minimums of build/coverage-gate.txt.
# Arguments:
#   Summary file.
# Returns:
#   0 when every value reaches its minimum, 1 otherwise.
#######################################
check_gate() {
  local summary="$1" failed=0 name min value
  while read -r name min; do
    case "${name}" in '' | '#'*) continue ;; esac
    value="$(measured "${summary}" "${name}")"
    if [[ -z "${value}" ]]; then
      echo "coverage gate: ${name} was not measured"
      failed=1
      continue
    fi
    if awk -v v="${value}" -v m="${min}" 'BEGIN { exit !(v < m) }'; then
      echo "coverage gate: ${name} ${value}% is below its minimum ${min}%"
      failed=1
    elif awk -v v="${value}" -v m="${min}" 'BEGIN { exit !(v >= m + 1) }'; then
      echo "coverage gate: ${name} ${value}% (minimum ${min}%: raise it in build/coverage-gate.txt)"
    else
      echo "coverage gate: ${name} ${value}% (minimum ${min}%)"
    fi
  done <"${ROOT}/build/coverage-gate.txt"
  return "${failed}"
}

#######################################
# The number of a "name=number" line of a part's .txt.
# Arguments:
#   File, name.
# Outputs:
#   The number to stdout (0 when it is not there).
#######################################
part_value() {
  local value
  value="$(sed -nE "s/^$2=([0-9]+).*/\1/p" "$1" | head -n 1)"
  echo "${value:-0}"
}

#######################################
# Keeps what the merge needs of one part of the suite: the raw coverage and the numbers of tests and assemblies.
# Arguments:
#   Output folder, shard (i/n), number of assemblies.
# Returns:
#   0, or 5 when the run left no single raw coverage file or no test results.
#######################################
save_part() {
  local out="$1" shard="$2" assemblies="$3" name trx total failed
  local reports distinct
  name="coverage-part-${shard%/*}-of-${shard#*/}"
  reports="$(find "${out}/results" -name coverage.cobertura.xml)"
  # the trx logger leaves a copy of the file under <run>/In/<machine>: the same bytes are the same measurement
  distinct="$(find "${out}/results" -name coverage.cobertura.xml -exec cksum {} + | awk '{ print $1, $2 }' | sort -u | wc -l)"
  if ((distinct != 1)); then
    echo "coverage part ${shard}: expected one coverage.cobertura.xml, found: ${reports}" >&2
    return 5
  fi
  trx="${out}/results/coverage.trx"
  total=0
  failed=0
  if [[ -f "${trx}" ]]; then
    total="$(sed -nE 's/.*<Counters total="([0-9]+)".*/\1/p' "${trx}" | head -n 1)"
    failed="$(sed -nE 's/.*<Counters .* failed="([0-9]+)".*/\1/p' "${trx}" | head -n 1)"
  fi
  if [[ "${total:-0}" == 0 ]]; then
    echo "coverage part ${shard}: no test ran (${trx})" >&2
    return 5
  fi
  rm -rf "${out}/parts"
  mkdir -p "${out}/parts"
  cp "${reports%%$'\n'*}" "${out}/parts/${name}.cobertura.xml"
  printf 'tests=%s\nfailed=%s\nassemblies=%s\n' "${total}" "${failed:-0}" "${assemblies}" >"${out}/parts/${name}.txt"
  echo "coverage part ${shard}: ${total} tests, ${assemblies} assemblies"
}

#######################################
# Checks that a folder has every part of one division of the suite.
# Arguments:
#   Folder with the coverage-part-* files, file that receives the line with the sum of the tests.
# Outputs:
#   The raw coverage files to stdout, separated by ";".
# Returns:
#   0, or 5 when a part is missing or empty, or belongs to another division.
#######################################
collect_parts() {
  local folder="$1" tests_file="$2" file name count="" i reports="" sum=0 failed=0 list=""
  for file in "${folder}"/coverage-part-*; do
    name="$(basename "${file}")"
    if ! [[ "${name}" =~ ^coverage-part-(0|[1-9][0-9]*)-of-([1-9][0-9]*)\.(cobertura\.xml|txt)$ ]]; then
      echo "coverage merge: unexpected file ${name} in ${folder} (no parts?)" >&2
      return 5
    fi
    if [[ -n "${count}" && "${count}" != "${BASH_REMATCH[2]}" ]] || ((BASH_REMATCH[1] >= BASH_REMATCH[2])); then
      echo "coverage merge: ${name} belongs to another division of the suite" >&2
      return 5
    fi
    count="${BASH_REMATCH[2]}"
  done
  for ((i = 0; i < count; i++)); do
    file="${folder}/coverage-part-${i}-of-${count}"
    if [[ ! -s "${file}.cobertura.xml" || ! -s "${file}.txt" ]]; then
      echo "coverage merge: part ${i}/${count} is missing" >&2
      return 5
    fi
    if [[ "$(part_value "${file}.txt" tests)" == 0 || "$(part_value "${file}.txt" assemblies)" == 0 ]]; then
      echo "coverage merge: part ${i}/${count} has no tests or no assemblies" >&2
      return 5
    fi
    sum=$((sum + $(part_value "${file}.txt" tests)))
    failed=$((failed + $(part_value "${file}.txt" failed)))
    list="${list:+${list} + }$(part_value "${file}.txt" tests)"
    reports="${reports:+${reports};}${file}.cobertura.xml"
  done
  echo "Tests: ${sum} (${list}), failed ${failed}" >"${tests_file}"
  printf '%s\n' "${reports}"
}

main() {
  local gate=0 a merge=""
  local -a positional=()
  for a in "$@"; do
    case "${a}" in
      --gate) gate=1 ;;
      --merge=?*) merge="${a#--merge=}" ;;
      --merge | --merge=)
        echo "coverage: --merge needs a folder: --merge=<folder>" >&2
        return 2
        ;;
      -h | --help)
        sed -n '3,19s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
        return 0
        ;;
      *) positional+=("${a}") ;;
    esac
  done
  local out="${positional[0]:-${TMPDIR:-/tmp}/vitasharp-coverage}"
  mkdir -p "${out}"
  out="$(cd "${out}" && pwd)"
  local results="${out}/results" shard="${VITASHARP_TEST_SHARD:-}" reports="" test_exit=0
  if [[ -n "${merge}" ]]; then
    reports="$(collect_parts "${merge}" "${out}/tests.txt")" || return $?
    cat "${out}/tests.txt"
  else
    rm -rf "${results}"
    run_tests "${results}" || test_exit=$?
  fi

  set -e
  local rg="${REPORTGENERATOR:-}"
  if [[ -z "${rg}" ]]; then
    local tools="${out}/tools"
    rg="${tools}/reportgenerator"
    if [[ ! -x "${rg}" ]]; then
      dotnet tool install dotnet-reportgenerator-globaltool --tool-path "${tools}" >/dev/null
    fi
  fi
  if [[ -z "${merge}" ]]; then
    reports="$(find "${results}" -name coverage.cobertura.xml | paste -sd ';' -)"
  fi
  if [[ -z "${reports}" ]]; then
    echo "no coverage.cobertura.xml under ${results}" >&2
    return 1
  fi
  "${rg}" "-reports:${reports}" "-targetdir:${out}/report" '-reporttypes:Html;MarkdownSummary;TextSummary'
  local summary="${out}/report/Summary.txt"
  head -n 20 "${summary}"
  grep -E '^VitaSharp\.[^ ]+ +[0-9.]+%$' "${summary}" || true
  local assemblies
  assemblies="$(sed -nE 's/^ *Assemblies: *([0-9]+).*/\1/p' "${summary}" | head -n 1)"
  if [[ -z "${assemblies}" || "${assemblies}" == 0 ]]; then
    echo "coverage is EMPTY: ${summary} reports no assemblies (coverlet found no sources); the measurement is not valid" >&2
    return 4
  fi
  if [[ -z "${merge}" && -n "${shard}" ]]; then
    save_part "${out}" "${shard}" "${assemblies}" || return $?
  fi
  if ((test_exit != 0)); then
    echo "tests failed (exit ${test_exit}); the report covers the tests that ran"
    return "${test_exit}"
  fi

  if ((gate == 1)); then
    check_gate "${summary}" || return 3
  fi
}

main "$@"
