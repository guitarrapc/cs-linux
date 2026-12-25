#!/usr/bin/env bash
# The block JIT's own checks, end to end (docs/speed.md, "Security and the block JIT"):
#   - shadow runs find a wrong translation (CSLINUX_BBJIT_INJECT makes one), keep kwemu's result,
#     write a bundle and quarantine the region; ON_DIVERGENCE=abort stops the process;
#   - scripts/bbjit-repro.py turns the bundle into a guest program that shows the divergence alone
#     (if clang and ld.lld are there);
#   - shadow runs of correct code find nothing (no false alarms) on the guest test programs and a
#     shell workload, checking every region and sampled;
#   - the in-guest fuzzer (scripts/jit-fuzz.sh) agrees with kwemu and finds the injected bug;
#   - a fault in translated code is reported and stops the process; other faults reach the runtime;
#   - a --record run replays the same (--replay) with the block JIT, translating the same, and
#     interpreted; a replay with the injected bug reports where it differs.
# usage: scripts/jit-safety-test.sh <cslinux binary>
set -euo pipefail
bin=$(realpath "$1")
# Translated from the start: the CLI otherwise leaves the first 30M instructions to kwemu.
export CSLINUX_BBJIT_WARMUP=${CSLINUX_BBJIT_WARMUP:-0}
# The JIT alone: not the host's own processor, the CLI's default where it can (--direct).
export CSLINUX_DIRECT=0
# Native code made on the guest's thread: with workers, a loaded host can finish /g/inject's loop
# before its region is made, and the injected bug never runs.
export CSLINUX_BBJIT_ASYNC=${CSLINUX_BBJIT_ASYNC:-0}
root=$(cd "$(dirname "$0")/.." && pwd)
guest="$root/tests/CsLinux.Tests/Guest"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
fail() { echo "::error::$*"; exit 1; }
run() { "$bin" --jit=block --timeout 600 -v "$guest:/g:ro" "$@"; }

# The interpreter: --jit=none where the CLI has it (block is its default there), else no --jit.
interp=(); "$bin" --help 2>&1 | grep -q -- "--jit=none" && interp=(--jit=none)
want=$("$bin" ${interp[@]+"${interp[@]}"} --timeout 600 -v "$guest:/g:ro" -c /g/inject)
echo "inject, interpreter: $want"

# 1. The injected bug is there without the checks (else the rest proves nothing).
got=$(CSLINUX_BBJIT_INJECT=movz-dead run -c /g/inject)
[ "$got" != "$want" ] || fail "CSLINUX_BBJIT_INJECT made no wrong translation"

# 2. Every region checked: the guest gets kwemu's result, a bundle is written, the region quarantined.
got=$(CSLINUX_BBJIT_INJECT=movz-dead CSLINUX_BBJIT_VERIFY=regions CSLINUX_BBJIT_BUNDLE_DIR="$work/b" CSLINUX_BBJIT_TRACE=1 run -c /g/inject 2>"$work/err")
[ "$got" = "$want" ] || fail "VERIFY=regions let a wrong translation through: $got"
grep -q "^bbjit: DIVERGENCE at " "$work/err" || fail "no divergence reported"
grep -qE "divergences [1-9].* quarantined " "$work/err" || fail "nothing quarantined"
bundle=$(ls "$work"/b/divergence-*.json | head -1)
[ -s "$bundle" ] || fail "no bundle written"
grep "^bbjit: DIVERGENCE" "$work/err" | cut -c1-200

# 3. Sampled checks find it too.
CSLINUX_BBJIT_INJECT=movz-dead CSLINUX_BBJIT_VERIFY=sample:5 CSLINUX_BBJIT_BUNDLE_DIR="$work/s" run -c /g/inject >/dev/null 2>"$work/err"
grep -q "^bbjit: DIVERGENCE at " "$work/err" || fail "VERIFY=sample:5 found no divergence"

# 4. ON_DIVERGENCE=abort stops the process.
if CSLINUX_BBJIT_INJECT=movz-dead CSLINUX_BBJIT_VERIFY=regions CSLINUX_BBJIT_ON_DIVERGENCE=abort CSLINUX_BBJIT_BUNDLE_DIR="$work/a" run -c /g/inject >/dev/null 2>"$work/err"; then
  fail "ON_DIVERGENCE=abort did not stop the process"
fi
ls "$work"/a/divergence-*.json >/dev/null || fail "no bundle before the abort"

# 4b. ON_DIVERGENCE=disable: the rest of the run on kwemu, the guest's result right.
got=$(CSLINUX_BBJIT_INJECT=movz-dead CSLINUX_BBJIT_VERIFY=sample:5 CSLINUX_BBJIT_ON_DIVERGENCE=disable CSLINUX_BBJIT_BUNDLE_DIR="$work/d" run -c '/g/inject; /g/inject' 2>"$work/err" | tail -1)
grep -q "translation off" "$work/err" || fail "ON_DIVERGENCE=disable did not turn translation off"
[ "$got" = "$want" ] || fail "after ON_DIVERGENCE=disable the guest still ran the wrong translation: $got"

# 5. The bundle as a guest program: the same everywhere without the bug, a divergence with it.
if command -v clang >/dev/null && command -v ld.lld >/dev/null; then
  mkdir "$work/r"
  python3 "$root/scripts/bbjit-repro.py" "$bundle" -o "$work/r/repro.c"
  clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static -fno-stack-protector -fuse-ld=lld \
    -Wl,--image-base=0x5a0000000000 "$work/r/repro.c" -o "$work/r/repro"
  for k in 1 2 3; do
    out=$("$bin" --jit=block --timeout 600 -v "$work/r:/r:ro" -c /r/repro) && break
    echo "$out" | grep -q "is taken" || fail "repro without the bug: $out"
  done
  echo "$out" | grep -q "all runs agree" || fail "repro without the bug: $out"
  out=$(CSLINUX_BBJIT_INJECT=movz-dead "$bin" --jit=block --timeout 600 -v "$work/r:/r:ro" -c /r/repro) && fail "repro with the bug agreed: $out"
  echo "$out" | grep -q "^DIVERGENCE" || fail "repro with the bug: $out"
  echo "repro: reproduced"
else
  echo "repro: skipped (no clang/ld.lld)"
fi

# 6. No false alarms: the flags and atomics programs and a shell workload, every region and sampled.
for p in flags atomics; do
  CSLINUX_BBJIT_VERIFY=regions CSLINUX_BBJIT_TRACE=1 run -c "/g/$p" >"$work/out" 2>"$work/err"
  grep -E "^bbjit: shadow runs" "$work/err"
  grep -q "divergences 0" "$work/err" || { grep "DIVERGENCE" "$work/err" | head; fail "$p: false divergence"; }
  [ "$(cat "$work/out")" = "$(run -c "/g/$p")" ] || fail "$p: output differs under VERIFY=regions"
done
script='i=0; s=0; while [ $i -lt 20000 ]; do s=$(( (s * 31 + i) % 1000003 )); i=$((i+1)); done; echo $s; seq 1 3000 | sort -r | md5sum'
CSLINUX_BBJIT_VERIFY=sample:50 CSLINUX_BBJIT_TRACE=1 run -c "$script" >"$work/out" 2>"$work/err"
grep -E "^bbjit: shadow runs" "$work/err"
grep -q "divergences 0" "$work/err" || { grep "DIVERGENCE" "$work/err" | head; fail "shell: false divergence"; }
grep -qE "shadow runs [1-9]" "$work/err" || fail "shell: no shadow run"

# 6b. Pages taken back on at an address space's return (CSLINUX_BBJIT_RESTORE, on by default):
# processes that map their own code at one address, shadow-run at every region, with none wrong.
CSLINUX_BBJIT_RESTORE=1 CSLINUX_BBJIT_VERIFY=regions CSLINUX_BBJIT_TRACE=1 run -c /g/spaces >"$work/out" 2>"$work/err"
grep -E "^bbjit: shadow runs" "$work/err"
grep -q "divergences 0" "$work/err" || { grep "DIVERGENCE" "$work/err" | head; fail "spaces: divergence with RESTORE=1"; }
[ "$(cat "$work/out")" = "722d7a0163c57960" ] || fail "spaces: wrong output with RESTORE=1: $(cat "$work/out")"
grep -qE "restored [1-9]" "$work/err" || fail "spaces: nothing restored with RESTORE=1"

# 7. The fuzzer: seeds 1-3 and 11 (which found CSNEG ..., NV clobbering lazy host flags) agree
# run by run; it finds the injected bug; its hash (of kwemu's results) is the interpreter's, also
# with the first tier alone (CSLINUX_BBJIT_INTERP=only: nothing translated).
"$root/scripts/jit-fuzz.sh" "$bin" 1 3 1000 || fail "fuzz found a translation that differs from kwemu"
"$root/scripts/jit-fuzz.sh" "$bin" 11 1 3000 || fail "fuzz seed 11 (regression)"
out=$(CSLINUX_BBJIT_INJECT=movz-dead CSLINUX_BBJIT_DETERMINISTIC=1 run -c "/g/fuzz 1 300" || true)
echo "$out" | grep -qE "mismatches=[1-9]" || fail "fuzz did not find the injected bug: $(echo "$out" | tail -1)"
a=$("$bin" ${interp[@]+"${interp[@]}"} --timeout 600 -v "$guest:/g:ro" -c "/g/fuzz 2 300" | grep -o "hash=.*")
b=$(CSLINUX_BBJIT_DETERMINISTIC=1 run -c "/g/fuzz 2 300" | grep -o "hash=.*")
[ "$a" = "$b" ] || fail "fuzz hash: interpreter $a, block JIT $b"
c=$(CSLINUX_BBJIT_INTERP=only run -c "/g/fuzz 2 300" | grep -o "hash=.*")
[ "$a" = "$c" ] || fail "fuzz hash: interpreter $a, first tier alone $c"

# 8. A fault in translated code (CSLINUX_BBJIT_INJECT=crash calls an undefined instruction in the
# arena): reported (regions, registers) and written to a crash file, then the process stops. Faults
# elsewhere still reach the runtime's handler (a NullReferenceException is caught).
if [ "$(uname -s)" = Linux ]; then
  # Translated on the guest's thread (DETERMINISTIC): with the native worker behind on a busy
  # runner, the short loop could end in the first tier before its native code was ready, and the
  # fault never ran.
  if CSLINUX_BBJIT_INJECT=crash CSLINUX_BBJIT_DETERMINISTIC=1 CSLINUX_BBJIT_BUNDLE_DIR="$work/c" run -c /g/inject >/dev/null 2>"$work/err"; then
    tail -20 "$work/err"
    fail "a fault in translated code did not stop the process"
  fi
  grep -q "in translated code at arena+" "$work/err" || { cat "$work/err"; fail "no crash report"; }
  ls "$work"/c/crash-*.txt >/dev/null || fail "no crash file"
  head -3 "$work/err"
  CSLINUX_BBJIT_INJECT=nre run -c 'echo ok' >"$work/out" 2>"$work/err" || { cat "$work/err"; fail "a runtime fault broke with the crash handler in place"; }
  grep -q "inject nre: caught" "$work/err" || { cat "$work/err"; fail "NullReferenceException not caught with the crash handler in place"; }
fi

# 9. Deterministic record/replay (--record/--replay): a recorded block-JIT run replays the same,
# twice with the block JIT (translating the same) and once interpreted, and a replay with the
# injected bug reports where it differs.
run --record "$work/rec" -c /g/inject >/dev/null
for k in 1 2; do
  CSLINUX_BBJIT_TRACE=1 run --replay "$work/rec" -c /g/inject >/dev/null 2>"$work/rep$k"
  grep "cslinux: replay:" "$work/rep$k"
  # The host may stop the guest before the last recorded event (its own packets after the exit
  # status, as a close): the run is the same up to there.
  grep -qE "same run as the recording|the same as the recording up to there" "$work/rep$k" || fail "replay $k differs from the recording"
  grep -q "same run as the recording" "$work/rep$k" && grep -oE "translated [0-9]+" "$work/rep$k" | tail -1 >"$work/t$k" || echo "partial" >"$work/t$k"
done
cat "$work/t1" "$work/t2"
grep -q partial "$work/t1" "$work/t2" || cmp -s "$work/t1" "$work/t2" || fail "two replays translated different counts"
"$bin" ${interp[@]+"${interp[@]}"} --timeout 600 -v "$guest:/g:ro" --replay "$work/rec" -c /g/inject >/dev/null 2>"$work/err"
grep -qE "same run as the recording|the same as the recording up to there" "$work/err" || { cat "$work/err"; fail "the interpreted replay differs from the block JIT's recording"; }
CSLINUX_BBJIT_INJECT=movz-dead run --replay "$work/rec" -c /g/inject >/dev/null 2>"$work/err" || true
grep "cslinux: replay:" "$work/err"
grep -q "differs from the recording" "$work/err" || fail "a replay with the injected bug did not differ"
# Two CPUs run one at a time, passing a baton at points of the guest's: a recording replays the same.
run --cpus 2 --record "$work/smp" -c '/g/atomics' >"$work/smp0"
run --cpus 2 --replay "$work/smp" -c '/g/atomics' >"$work/smp1" 2>"$work/err"
grep "cslinux: replay:" "$work/err"
grep -qE "same run as the recording|the same as the recording up to there" "$work/err" || fail "the --cpus 2 replay differs from the recording"
cmp -s "$work/smp0" "$work/smp1" || fail "the --cpus 2 replay printed something else"

# Console input is recorded too: a replay without it prints the same console (boot log included,
# its times being virtual).
printf 'echo console $((6*7))\nhead -c 4 /dev/urandom | od -An -tx1\nexit\n' | "$bin" --jit=block --timeout 600 --record "$work/con" | grep -v "after [0-9.]*s\]" >"$work/con0"
"$bin" --jit=block --timeout 600 --replay "$work/con" </dev/null 2>"$work/err" | grep -v "after [0-9.]*s\]" >"$work/con1"
grep -q "console 42" "$work/con0" || fail "console input did not reach the guest"
cmp -s "$work/con0" "$work/con1" || { diff "$work/con0" "$work/con1" | head; fail "the console replay printed something else"; }
grep -qE "same run as the recording|the same as the recording up to there" "$work/err" || { cat "$work/err"; fail "the console replay differs"; }
echo "jit safety: ok"
