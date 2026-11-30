#!/usr/bin/env bash
#
# Runs the test suite (tests/VitaSharp.Tests) as N shards in parallel, one test process per shard
# (VITASHARP_TEST_SHARD=i/N: the test classes whose hash of the full name modulo N is i), joins their results and
# fails when a shard fails, when a run was aborted, or when the shards do not add up to the whole suite. Each shard is
# a process of its own, with its own static state, so the serial "guest" collection becomes N queues. Same as
# build/test-shards.ps1.

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ROOT
readonly TEST_PROJECT="tests/VitaSharp.Tests"

#######################################
# Prints the usage.
# Outputs:
#   The usage text to stdout.
#######################################
usage() {
  cat <<'USAGE'
Usage: build/test-shards.sh [--shards N] [--filter F] [--configuration C] [--no-build] [--results-directory D]
                            [--help] [-- <dotnet test arguments>]
  Runs tests/VitaSharp.Tests as N shards in parallel (default 2), each in its own test process
  (VITASHARP_TEST_SHARD=i/N), and joins the results. Fails when a shard fails, when a run was aborted (test host
  crash), when a shard has no summary, when the shards' listings (dotnet test --list-tests) do not add up to the
  listing of the whole suite, or when a shard ran fewer tests than it lists.
  --shards N             number of shards (default 2; 1 = the whole suite in one process)
  --filter F             dotnet test filter (default "Category!=Slow")
  --configuration C      build configuration (default Release)
  --no-build             run the tests already built (default: build the test project first, -m:2)
  --results-directory D  folder for the shards' logs and .trx files (default: a new temporary folder, kept)
  Arguments after -- go to every dotnet test run (e.g. -- --blame-hang --blame-hang-timeout 10m).
USAGE
}

#######################################
# Prints an error and exits.
# Arguments:
#   Message.
#######################################
die() {
  echo "test-shards: $*" >&2
  exit 1
}

#######################################
# Counts the tests dotnet test --list-tests prints.
# Arguments:
#   Shard ("" = the whole suite), configuration, filter.
# Outputs:
#   The count to stdout.
#######################################
list_count() {
  local shard="$1" configuration="$2" filter="$3" listing
  listing="$(VITASHARP_TEST_SHARD="${shard}" dotnet test "${TEST_PROJECT}" -c "${configuration}" --no-build \
    --list-tests --filter "${filter}")" || return 1
  printf '%s\n' "${listing}" | grep -c '^    [^ ]' || true
}

#######################################
# Prints one field of the summary line of a dotnet test log.
# Arguments:
#   Path of the log, field name (Failed, Passed, Skipped, Total).
# Outputs:
#   The number (empty without a summary).
#######################################
summary_field() {
  sed -nE "s/^(Passed|Failed)!.*[ ,]$2: *([0-9]+).*/\\2/p" "$1" | tail -n 1
}

main() {
  local shards=2 filter="Category!=Slow" configuration="Release" build=1 results=""
  local -a extra=()
  while (($# > 0)); do
    case "$1" in
      --help | -h)
        usage
        return 0
        ;;
      --shards)
        shards="${2:?--shards needs a number}"
        shift 2
        ;;
      --filter)
        filter="${2:?--filter needs a value}"
        shift 2
        ;;
      --configuration | -c)
        configuration="${2:?--configuration needs a value}"
        shift 2
        ;;
      --no-build)
        build=0
        shift
        ;;
      --results-directory)
        results="${2:?--results-directory needs a folder}"
        shift 2
        ;;
      --)
        shift
        extra=("$@")
        break
        ;;
      *)
        die "unknown argument: $1 (see --help)"
        ;;
    esac
  done
  if ! [[ "${shards}" =~ ^[1-9][0-9]*$ ]]; then
    die "--shards must be a positive number: ${shards}"
  fi
  # English output from dotnet: the summaries and the abort message are read from it; no crash dumps
  export DOTNET_CLI_UI_LANGUAGE=en
  export DOTNET_DbgEnableMiniDump=0
  ulimit -c 0 2>/dev/null || true
  if [[ -z "${results}" ]]; then
    results="$(mktemp -d)"
  fi
  mkdir -p "${results}"
  cd "${ROOT}"

  if ((build == 1)); then
    echo "test-shards: build of the tests"
    dotnet build "${TEST_PROJECT}" -c "${configuration}" -m:2 -p:UseSharedCompilation=false -nologo -v q \
      >"${results}/build.log" 2>&1 || { tail -30 "${results}/build.log"; die "build of the tests"; }
  fi

  local whole i listed_sum=0
  whole="$(list_count "" "${configuration}" "${filter}")" || die "dotnet test --list-tests failed"
  local -a listed=()
  for ((i = 0; i < shards; i++)); do
    listed[i]="$(list_count "${i}/${shards}" "${configuration}" "${filter}")" \
      || die "shard ${i}/${shards}: dotnet test --list-tests failed"
    listed_sum=$((listed_sum + listed[i]))
  done
  if ((listed_sum != whole)); then
    die "the shards list ${listed_sum} tests, the whole suite ${whole}"
  fi
  echo "test-shards: ${shards} shards, ${whole} tests listed (${listed[*]})"

  local -a pids=()
  for ((i = 0; i < shards; i++)); do
    VITASHARP_TEST_SHARD="${i}/${shards}" dotnet test "${TEST_PROJECT}" -c "${configuration}" --no-build \
      --filter "${filter}" --results-directory "${results}/shard-${i}" --logger "trx;LogFileName=shard-${i}.trx" \
      "${extra[@]+"${extra[@]}"}" >"${results}/shard-${i}.log" 2>&1 &
    pids[i]=$!
  done
  local -a codes=()
  for ((i = 0; i < shards; i++)); do
    codes[i]=0
    wait "${pids[i]}" || codes[i]=$?
  done

  local failures=0 total_sum=0 passed_sum=0 failed_sum=0 skipped_sum=0 log total
  for ((i = 0; i < shards; i++)); do
    log="${results}/shard-${i}.log"
    total="$(summary_field "${log}" Total)"
    echo "test-shards: shard ${i}/${shards}: exit ${codes[i]}, $(grep -E '^(Passed|Failed)!' "${log}" | tail -n 1)"
    if ((codes[i] != 0)); then
      grep -E '^\s+Failed |\[FAIL\]' "${log}" | head -20 >&2 || true
      echo "test-shards: shard ${i}/${shards}: dotnet test exited with ${codes[i]}" >&2
      failures=$((failures + 1))
    fi
    if grep -Eq "Test Run Aborted|Test host process crashed|test run was aborted" "${log}"; then
      echo "test-shards: shard ${i}/${shards}: the test run was aborted (test host crash): not every test ran" >&2
      failures=$((failures + 1))
    fi
    if [[ -z "${total}" ]]; then
      echo "test-shards: shard ${i}/${shards}: no test summary in the output of dotnet test" >&2
      failures=$((failures + 1))
      continue
    fi
    if ((total < listed[i])); then
      echo "test-shards: shard ${i}/${shards}: ${total} tests ran, ${listed[i]} listed" >&2
      failures=$((failures + 1))
    fi
    total_sum=$((total_sum + total))
    passed_sum=$((passed_sum + $(summary_field "${log}" Passed)))
    failed_sum=$((failed_sum + $(summary_field "${log}" Failed)))
    skipped_sum=$((skipped_sum + $(summary_field "${log}" Skipped)))
  done
  echo "test-shards: total ${total_sum} (passed ${passed_sum}, failed ${failed_sum}, skipped ${skipped_sum})," \
    "${whole} listed; logs in ${results}"
  if ((failures > 0)); then
    die "${failures} problem(s) in the shards"
  fi
  echo "test-shards: ok"
}

main "$@"
