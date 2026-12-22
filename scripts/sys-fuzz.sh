#!/usr/bin/env bash
# Syscall fuzzing in the guest (tests/CsLinux.Tests/Guest/sysfuzz.c): each seed makes <calls>
# random syscalls with random arguments on files of a host directory share, sockets (vsock to the
# host's own ports, the network), pipes and devices, with children that call at the same time.
# The guest may get any error; the host must not crash (no .NET exception, no signal), must not
# hang (each seed has a time limit), and must not change anything outside the share: beside it lies
# a directory with a file that the share's symbolic links point to, which must stay as it was.
# A failing seed reproduces with the command it prints; add -v to the guest's arguments to print
# each call (the last line before a hang names the call).
# usage: scripts/sys-fuzz.sh <cslinux binary> [first seed] [seeds] [calls] [extra cslinux options...]
set -uo pipefail
bin=$(realpath "$1")
first=${2:-1}; seeds=${3:-8}; calls=${4:-20000}
shift $(( $# < 4 ? $# : 4 ))
root=$(cd "$(dirname "$0")/.." && pwd)
guest="$root/tests/CsLinux.Tests/Guest"
work=$(mktemp -d)
trap 'chmod -R u+rwX "$work" 2>/dev/null; rm -rf "$work"' EXIT
failed=0
inventory() { (cd "$work" && find . -path ./export -prune -o -print0 | sort -z | xargs -0 stat -c '%n %F %a %s %Y' && find outside -type f -print0 | sort -z | xargs -0 sha256sum) 2>&1; }
for s in $(seq "$first" $((first + seeds - 1))); do
  chmod -R u+rwX "$work" 2>/dev/null; rm -rf "${work:?}"/*
  mkdir -p "$work/export/sub" "$work/outside/dir"
  echo "outside the share" > "$work/outside/canary"
  echo "x" > "$work/outside/dir/inner"
  ln -s ../outside "$work/export/lnk"
  ln -s "$work/outside" "$work/export/abs"
  echo "in the share" > "$work/export/a"
  before=$(inventory)
  cmd=("$bin" "$@" --timeout 600 -v "$work/export:/v" -v "$guest:/g:ro" -c "/g/sysfuzz $s $calls /v")
  start=$(date +%s)
  out=$(timeout -k 10 900 "${cmd[@]}" 2>&1)
  code=$?
  took=$(( $(date +%s) - start ))
  # Anywhere in a line: the fuzzer writes random bytes to its stdout too, which may end in no newline.
  line=$(echo "$out" | grep -ao "SYSFUZZ seed=.*" | tail -1 || true)
  after=$(inventory)
  why=""
  if [ $code -eq 124 ] || [ $code -eq 137 ]; then why="the host hung (no end within 900s)"
  elif echo "$out" | grep -qE "Unhandled exception|^\s+at [A-Za-z0-9_.]+\(|Fatal error|SIGSEGV|core dumped|internal error"; then why="the host crashed"
  elif [ $code -ge 128 ]; then why="cslinux ended by signal $((code - 128))"
  elif [ "$before" != "$after" ]; then why="the guest changed what is outside its share"
  elif [ -z "$line" ]; then why="the guest's fuzzer did not finish (exit $code)"
  fi
  echo "${line:-seed $s: no result} (${took}s, exit $code)"
  if [ -n "$why" ]; then
    failed=1
    echo "::error::sys-fuzz seed $s: $why; reproduce: ${cmd[*]}"
    echo "$out" | tail -40
    if [ "$before" != "$after" ]; then diff <(echo "$before") <(echo "$after") | head -20; fi
  fi
done
exit $failed
