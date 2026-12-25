#!/usr/bin/env bash
# Differential fuzzing of the block JIT's translators against kwemu, in the guest
# (tests/CsLinux.Tests/Guest/fuzz.c): each seed runs <cases> random instruction sequences, each
# 12 times from the same state, the first runs on the first tier (and kwemu) and the later ones
# translated (CSLINUX_BBJIT_DETERMINISTIC=1); every run must match the first. Each seed runs again
# with the first runs on kwemu alone (CSLINUX_BBJIT_INTERP=0): the hash of all the runs' results
# must be the same, so the first tier agrees with kwemu; and so must the decoded-form interpreter's
# (CSLINUX_INTERP=decoded --jit=none). A failing seed prints the case's words and
# inputs and reproduces with:  cslinux --jit=block -v <Guest>:/g:ro -c '/g/fuzz <seed> <cases>'
# usage: scripts/jit-fuzz.sh <cslinux binary> [first seed] [seeds] [cases]
set -uo pipefail
bin=$(realpath "$1")
# Translated from the start: the CLI otherwise leaves the first 30M instructions to kwemu.
export CSLINUX_BBJIT_WARMUP=${CSLINUX_BBJIT_WARMUP:-0}
# The JIT alone: not the host's own processor, the CLI's default where it can (--direct).
export CSLINUX_DIRECT=0
first=${2:-1}; seeds=${3:-8}; cases=${4:-2000}
root=$(cd "$(dirname "$0")/.." && pwd)
guest="$root/tests/CsLinux.Tests/Guest"
failed=0
for s in $(seq "$first" $((first + seeds - 1))); do
  out=$(CSLINUX_BBJIT_DETERMINISTIC=1 "$bin" --jit=block --timeout 900 -v "$guest:/g:ro" -c "/g/fuzz $s $cases" 2>&1)
  line=$(echo "$out" | grep "^FUZZ " || true)
  echo "${line:-seed $s: no result}"
  if [ -z "$line" ] || ! echo "$line" | grep -q " mismatches=0 "; then
    failed=1
    echo "::error::fuzz seed $s: $(echo "$out" | grep -m1 -A1 MISMATCH | head -c 300)"
    echo "$out" | grep -A40 MISMATCH | head -120
    continue
  fi
  ref=$(CSLINUX_BBJIT_INTERP=0 CSLINUX_BBJIT_DETERMINISTIC=1 "$bin" --jit=block --timeout 900 -v "$guest:/g:ro" -c "/g/fuzz $s $cases" 2>&1 | grep -o "hash=[0-9a-f]*" || true)
  if [ "$ref" != "$(echo "$line" | grep -o "hash=[0-9a-f]*")" ]; then
    failed=1
    echo "::error::fuzz seed $s: the first tier's hash differs from kwemu's (${ref:-no result}); find the case with CSLINUX_BBJIT_INTERP=only and -v"
  fi
  # The decoded-form interpreter (CSLINUX_INTERP=decoded, docs/speed.md) against kwemu too.
  dec=$(CSLINUX_INTERP=decoded "$bin" --jit=none --timeout 900 -v "$guest:/g:ro" -c "/g/fuzz $s $cases" 2>&1 | grep -o "hash=[0-9a-f]*" || true)
  if [ "$dec" != "$ref" ]; then
    failed=1
    echo "::error::fuzz seed $s: the decoded-form interpreter's hash differs from kwemu's (${dec:-no result}); find the case with CSLINUX_INTERP=decoded --jit=none and -v"
  fi
done
exit $failed
