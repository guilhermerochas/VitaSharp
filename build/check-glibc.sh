#!/usr/bin/env bash
#
# Fails when a Linux package needs a newer C library than the oldest Ubuntu LTS still in standard support has.
# Usage: build/check-glibc.sh [--glibc=2.35] [--glibcxx=3.4.30] <package.AppImage|package.tar.gz|folder>...
# Linux only (objdump from binutils); run by the CI after the Linux packages are built.
#
# Every ELF file inside (the executable, the bundled .so libraries) is read with objdump -p; its "Version References"
# are the symbol versions it needs from the system: GLIBC_x.y from libc/libm/libdl/libpthread and GLIBCXX_x.y.z from
# libstdc++. A program links against the versions of the system it was built on, so one built on a newer system does
# not start on an older one ("version `GLIBC_2.38' not found"). The defaults are Ubuntu 22.04's: glibc 2.35 and the
# libstdc++ of GCC 12 (GLIBCXX_3.4.30). The AppImage catalog tests on the oldest LTS in standard support.

set -euo pipefail

WORK=""

#######################################
# Prints the highest of the version numbers read from stdin (one per line), or nothing.
#######################################
highest() {
  sort -t. -k1,1n -k2,2n -k3,3n | tail -n 1
}

#######################################
# Tells whether version $1 is newer than version $2.
#######################################
newer_than() {
  [[ "$1" != "$2" && "$(printf '%s\n%s\n' "$1" "$2" | highest)" == "$1" ]]
}

#######################################
# Unpacks a package into a folder.
# Arguments:
#   Package (AppImage, tar.gz or folder), destination folder.
# Outputs:
#   The folder to scan.
#######################################
unpack() {
  local package="$1" dest="$2"
  if [[ -d "${package}" ]]; then
    echo "${package}"
    return 0
  fi
  mkdir -p "${dest}"
  case "${package}" in
    *.AppImage)
      # the AppImage runtime unpacks itself into ./squashfs-root, without FUSE
      local abs
      abs="$(cd "$(dirname "${package}")" && pwd)/$(basename "${package}")"
      chmod +x "${abs}"
      (cd "${dest}" && "${abs}" --appimage-extract > /dev/null)
      echo "${dest}/squashfs-root"
      ;;
    *.tar.gz)
      tar -C "${dest}" -xzf "${package}"
      echo "${dest}"
      ;;
    *)
      echo "error: unknown package type: ${package}" >&2
      return 1
      ;;
  esac
}

main() {
  if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    sed -n '3,5s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"
    return 0
  fi
  local max_glibc="2.35" max_glibcxx="3.4.30" arg
  local -a packages=()
  for arg in "$@"; do
    case "${arg}" in
      --glibc=*) max_glibc="${arg#--glibc=}" ;;
      --glibcxx=*) max_glibcxx="${arg#--glibcxx=}" ;;
      *) packages+=("${arg}") ;;
    esac
  done
  if [[ ${#packages[@]} -eq 0 ]]; then
    echo "error: no package given (see --help)" >&2
    return 2
  fi
  command -v objdump > /dev/null || { echo "error: objdump not found (install binutils)" >&2; return 2; }

  local bad=0 package root file needs glibc glibcxx elf_count
  WORK="$(mktemp -d)"
  trap 'rm -rf "${WORK:?}"' EXIT
  for package in "${packages[@]}"; do
    root="$(unpack "${package}" "${WORK}/$(basename "${package}")")"
    elf_count=0
    local all_glibc="" all_glibcxx=""
    while IFS= read -r -d '' file; do
      # ELF files only: the magic number 7f 45 4c 46
      [[ "$(head -c 4 "${file}" | od -An -tx1 | tr -d ' \n')" == "7f454c46" ]] || continue
      elf_count=$((elf_count + 1))
      needs="$(objdump -p "${file}" | awk '/^Version References:/ { on = 1; next } on && NF == 0 { on = 0 } on && NF == 4 { print $4 }')"
      glibc="$(grep -o '^GLIBC_[0-9.]*$' <<< "${needs}" | sed 's/^GLIBC_//' | highest || true)"
      glibcxx="$(grep -o '^GLIBCXX_[0-9.]*$' <<< "${needs}" | sed 's/^GLIBCXX_//' | highest || true)"
      all_glibc+="${glibc}"$'\n'
      all_glibcxx+="${glibcxx}"$'\n'
      if [[ -n "${glibc}" ]] && newer_than "${glibc}" "${max_glibc}"; then
        echo "error: ${file#"${root}/"} needs GLIBC_${glibc} (newer than ${max_glibc}): $(grep -o '^GLIBC_[0-9.]*$' <<< "${needs}" | sed 's/^GLIBC_//' | sort -u | while read -r v; do newer_than "${v}" "${max_glibc}" && printf 'GLIBC_%s ' "${v}"; done)" >&2
        bad=1
      fi
      if [[ -n "${glibcxx}" ]] && newer_than "${glibcxx}" "${max_glibcxx}"; then
        echo "error: ${file#"${root}/"} needs GLIBCXX_${glibcxx} (newer than ${max_glibcxx})" >&2
        bad=1
      fi
    done < <(find "${root}" -type f -print0)
    if [[ ${elf_count} -eq 0 ]]; then
      echo "error: no ELF file in ${package}" >&2
      bad=1
    fi
    echo "$(basename "${package}"): ${elf_count} ELF files, highest GLIBC_$(grep . <<< "${all_glibc}" | highest || true)," \
      "highest GLIBCXX_$(grep . <<< "${all_glibcxx}" | highest || true) (limits ${max_glibc} / ${max_glibcxx})"
  done
  if [[ ${bad} -ne 0 ]]; then
    echo "error: the package needs a newer C library than glibc ${max_glibc} / GLIBCXX_${max_glibcxx}: build it on the" \
      "oldest supported Ubuntu LTS (ubuntu-22.04 runner)" >&2
    return 1
  fi
  return 0
}

main "$@"
