#!/usr/bin/env bash
#
# Sets up the test game's plugins (README.md, "Plugins") in a VitaSharp data folder: copies the built modules
# (build/plugins) into ur0:tai and/or ux0:tai, writes the plugin configuration (config.txt) and the expectation the
# app's "kplugin" area checks against (ux0:data/VSTEST/kplugin_expect.txt).
#
# Usage: plugins/setup_plugins.sh <data folder> <ur0|ux0|both> <on|off>
#   ur0 | ux0  the configuration is ur0:tai/config.txt or ux0:tai/config.txt (the modules next to it)
#   both       both configurations, each naming the modules next to it: ux0:tai is the one that counts
#   on | off   what the app expects: the plugins loaded (VitaSharp: --kernel-plugins=on) or no plugin loaded
#
# It also removes the emulator's own copy of an earlier configuration (ur0:kernel_plugins/config.txt), so the
# configuration written here is the one read. Nothing outside <data folder>/fs is touched.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR
readonly BUILT_DIR="${SCRIPT_DIR}/../build/plugins"
readonly TITLE_ID="VSTEST001"
readonly MODULES="testkmod.skprx testkorder.skprx testkfail.skprx testknores.skprx testkorphan.skprx
testkcorrupt.skprx testumod.suprx testumod_all.suprx testumod_other.suprx"

#######################################
# Prints an error and exits.
# Arguments:
#   Message.
#######################################
die() {
  echo "setup_plugins.sh: $*" >&2
  exit 1
}

#######################################
# Prints the usage.
#######################################
usage() {
  sed -n '2,13p' "${BASH_SOURCE[0]}"
}

#######################################
# Copies the modules into <fs>/<root>/tai and writes the configuration there, naming them as <root>:tai/<file>.
# Arguments:
#   The fs folder, the root (ur0 or ux0).
#######################################
write_configuration() {
  local fs="$1"
  local root="$2"
  local tai="${fs}/${root}/tai"
  local module
  mkdir -p "${tai}"
  for module in ${MODULES}; do
    cp "${BUILT_DIR}/${module}" "${tai}/${module}"
  done
  {
    echo "# VitaSharp test game plugins (tests/VitaSharp.TestGame/plugins/setup_plugins.sh)"
    echo "*KERNEL"
    echo "${root}:tai/testkmod.skprx"
    echo "${root}:tai/testkmissing.skprx"
    echo "${root}:tai/testkcorrupt.skprx"
    echo "${root}:tai/testkorphan.skprx"
    echo "${root}:tai/testkfail.skprx"
    echo "${root}:tai/testknores.skprx"
    echo "${root}:tai/testkorder.skprx"
    echo "*ALL"
    echo "${root}:tai/testumod_all.suprx"
    echo "*${TITLE_ID}"
    echo "${root}:tai/testumod.suprx"
    echo "*NPXS19999"
    echo "${root}:tai/testumod_other.suprx"
  } > "${tai}/config.txt"
  echo "wrote ${tai}/config.txt"
}

main() {
  if [[ $# -eq 1 && ( "$1" == "-h" || "$1" == "--help" ) ]]; then
    usage
    exit 0
  fi
  if [[ $# -ne 3 ]]; then
    usage >&2
    exit 2
  fi
  local data="$1"
  local where="$2"
  local expect="$3"
  case "${where}" in
    ur0 | ux0 | both) ;;
    *) die "the configuration is ur0, ux0 or both, not ${where}" ;;
  esac
  case "${expect}" in
    on | off) ;;
    *) die "the expectation is on or off, not ${expect}" ;;
  esac
  [[ -f "${BUILT_DIR}/testkmod.skprx" ]] || die "no ${BUILT_DIR}/testkmod.skprx (build the test game first)"

  local fs="${data}/fs"
  rm -f "${fs}/ur0/tai/config.txt" "${fs}/ux0/tai/config.txt"
  rm -f "${fs}/ur0/kernel_plugins/config.txt" "${fs}/ur0/kernel_plugins/config.txt.bak"
  local read_root="${where}"
  if [[ "${where}" == "both" ]]; then
    write_configuration "${fs}" ur0
    write_configuration "${fs}" ux0
    read_root="ux0"
  else
    write_configuration "${fs}" "${where}"
  fi

  local expectation="off"
  if [[ "${expect}" == "on" ]]; then
    expectation="on ${read_root}"
  fi
  mkdir -p "${fs}/ux0/data/VSTEST"
  echo "${expectation}" > "${fs}/ux0/data/VSTEST/kplugin_expect.txt"
  echo "expectation: ${expectation}"
}

main "$@"
