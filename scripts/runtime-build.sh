#!/usr/bin/env bash
# Builds dotnet/runtime inside cs-linux: a Debian guest (linux/arm64) with the repository's Linux
# build requirements from apt, the sources and the build output on an ext4 disk image of the host.
#   scripts/runtime-build.sh <cslinux> <disk image> [<git ref> [<subsets> [build.sh arguments...]]]
# ref defaults to main, subsets to clr.native+libs.native (build.sh -subset). The image is made
# (sparse, 60 GB) if it is missing; an existing one is reused, so a second run continues the build.
# CSLINUX_RUNTIME_PROXY / CSLINUX_RUNTIME_CA: a proxy and a CA bundle for the guest, as in
# scripts/compat-test.sh. CSLINUX_RUNTIME_CPUS (default 4) and CSLINUX_RUNTIME_TIMEOUT (seconds).
# CSLINUX_RUNTIME_JIT: cslinux's --jit (default: the CLI's, block), e.g. none for an interpreter.
# CSLINUX_RUNTIME_TESTS: library names (e.g. "System.Collections System.Text.Json") whose tests run
# in the guest after a successful build (their tests/*.Tests.csproj with /t:Test; needs libs built).
set -euo pipefail
bin="${1:?usage: runtime-build.sh <cslinux> <disk image> [ref [subsets [args...]]]}"
img="${2:?usage: runtime-build.sh <cslinux> <disk image> [ref [subsets [args...]]]}"
ref="${3:-main}"
subsets="${4:-clr.native+libs.native}"
shift $(( $# < 4 ? $# : 4 ))
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cp "$here/runtime-build/guest.sh" "$work/"
if [ -n "${CSLINUX_RUNTIME_CA:-}" ]; then cp "$CSLINUX_RUNTIME_CA" "$work/ca.crt"; fi
if [ -n "${CSLINUX_RUNTIME_TESTS:-}" ]; then echo "$CSLINUX_RUNTIME_TESTS" > "$work/tests"; fi
if [ ! -e "$img" ]; then
  truncate -s 60G "$img"
  mkfs.ext4 -q -F "$img"
fi
net=(--allow '*')
if [ -n "${CSLINUX_RUNTIME_PROXY:-}" ]; then net+=(--proxy "$CSLINUX_RUNTIME_PROXY"); fi
# Host-side watchdog: cslinux's CPU time every 10 minutes, so a hang shows whether the process
# spins (CPU time grows) or sleeps; at the end, per-thread CPU and state.
"$bin" ${CSLINUX_RUNTIME_JIT:+--jit="$CSLINUX_RUNTIME_JIT"} --distro debian -u root -m 4000 --cpus "${CSLINUX_RUNTIME_CPUS:-4}" --disk "$img" "${net[@]}" \
  --timeout "${CSLINUX_RUNTIME_TIMEOUT:-20000}" --put "$work:/root" \
  -- sh "/root/$(basename "$work")/guest.sh" "$ref" "$subsets" -c Release "$@" &
pid=$!
(
  start=$(date +%s); limit=$(( ${CSLINUX_RUNTIME_TIMEOUT:-20000} - 120 )); i=0; fired=
  while sleep 60 && [ -d "/proc/$pid" ]; do
    i=$(( i + 1 )); el=$(( $(date +%s) - start ))
    if [ $(( i % 10 )) = 0 ]; then echo "host: cslinux elapsed $el s, cpu time $(ps -o time= -p "$pid")"; fi
    if [ -z "$fired" ] && [ "$el" -ge "$limit" ]; then
      fired=1
      echo "host: cslinux near --timeout, busiest threads (top, 5 s):"
      top -H -b -n 2 -d 5 -p "$pid" | awk '/^top -/{n++} n==2' | head -40
    fi
  done
) &
dog=$!
code=0
wait "$pid" || code=$?
kill "$dog" 2>/dev/null || true
exit "$code"
