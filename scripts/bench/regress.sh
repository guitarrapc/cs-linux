#!/usr/bin/env bash
# Performance regression check: the same embedded programs (scripts/bench/embed/cs) built against
# two commits of CsLinux.Core, run on this machine one after the other (base, head, base, head,
# ...), as NativeAOT and under the JIT. Comparing two builds on one machine at the same time cancels
# most of a cloud runner's swing (whole runs differ by 10-15%; interleaved pairs much less).
#
#   scripts/bench/regress.sh [--base REF] [--head REF] [-n RUNS] [--threshold PCT]
#                            [--hosts "aot jit"] [--rows "first boot cpu-interp cpu-block web"]
#
# --base defaults to origin/main; --head to the working tree. Rows (medians of RUNS processes, ms):
#   first      a new machine's first command, from a boot template (the default)
#   boot       the same, booting the kernel (CSLINUX_TEMPLATE=0)
#   cpu-interp CPU-bound guest work (a shell loop, sha256sum) with the guest CPU's interpreter
#   cpu-block  the same with the block JIT (GuestJit.BasicBlock)
#   web        a Lambda Web Function's cold start: restore a snapshot of httpd, the first HTTP 200
# Hosts: aot (NativeAOT, as the CLI), jit (the published IL under the JIT, with the packages'
# ReadyToRun code where they have it, as an app with a PackageReference runs).
#
# Prints a Markdown table, and exits 1 when a row's head is slower than its base by more than
# PCT percent (default 15) and 3 ms on both its time and the process's CPU time (cpu rows), after a
# second set of runs confirms it; exits 2 when a side does not build or prepare (the bench program
# uses API a base that old lacks), with nothing compared. REGRESS_OUT=file also writes the table there.
# The bench program sticks to API both sides have: what MachineConfig had at v0.1.0.
set -euo pipefail

base_ref=origin/main head_ref="" runs=5 threshold=15
hosts="aot jit" rows="first boot cpu-interp cpu-block web"
while [ $# -gt 0 ]; do
  case "$1" in
    --base) base_ref="$2"; shift 2 ;;
    --head) head_ref="$2"; shift 2 ;;
    -n) runs="$2"; shift 2 ;;
    --threshold) threshold="$2"; shift 2 ;;
    --hosts) hosts="$2"; shift 2 ;;
    --rows) rows="$2"; shift 2 ;;
    *) sed -n '2,/^set -e/p' "$0" | sed '$d; s/^# \{0,1\}//' >&2; exit 2 ;;
  esac
done

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
work=$(mktemp -d)
cleanup() {
  for t in "$work"/tree-*; do [ -d "$t" ] && git -C "$root" worktree remove --force "$t" >/dev/null 2>&1; done
  rm -rf "$work"
}
trap cleanup EXIT
rid=$(dotnet --info | sed -n 's/^ *RID: *//p' | head -1)

# The source of each side: a worktree of REF, or the working tree. The bench program is always this
# tree's, so both sides run the same program.
tree_of() { # side ref
  if [ -z "$2" ]; then echo "$root"; return; fi
  git -C "$root" worktree add --detach "$work/tree-$1" "$2" >/dev/null 2>&1
  rm -rf "$work/tree-$1/scripts/bench/embed/cs"
  mkdir -p "$work/tree-$1/scripts/bench/embed"
  cp -r "$here/embed/cs" "$work/tree-$1/scripts/bench/embed/cs"
  rm -rf "$work/tree-$1/scripts/bench/embed/cs/bin" "$work/tree-$1/scripts/bench/embed/cs/obj"
  echo "$work/tree-$1"
}
describe() { git -C "$root" log -1 --format='%h %s' "${1:-HEAD}" | cut -c1-72; }

build() { # side tree
  local side=$1 tree=$2 prog="$2/scripts/bench/embed/cs" out="$work/$1"
  if [[ " $hosts " == *" aot "* ]]; then
    dotnet publish "$prog" -c Release -r "$rid" -p:PublishAot=true -o "$out/aot" >&2 || return 1
  fi
  if [[ " $hosts " == *" jit "* ]]; then
    dotnet publish "$prog" -c Release -r "$rid" --self-contained false -o "$out/jit" >&2 || return 1
    # The CsLinux package carries CsLinux.Core compiled ahead of time for linux-x64 and linux-arm64
    # (embed.sh does the same).
    case "$rid" in
      linux-x64|linux-arm64)
        dotnet publish "$tree/src/CsLinux.Core" -c Release -r "$rid" --self-contained false -p:PublishReadyToRun=true -o "$out/core-r2r" >&2 || return 1
        cp "$out/core-r2r/CsLinux.Core.dll" "$out/jit/" ;;
    esac
  fi
  rm -rf "$prog/bin" "$prog/obj"
}

base_tree=$(tree_of base "$base_ref")
head_tree=$(tree_of head "$head_ref")
unusable() { echo "Not compared: $1 (base $(describe "$base_ref"))" | tee "${REGRESS_OUT:-/dev/null}"; exit 2; }
build base "$base_tree" || unusable "the bench program did not build against the base"
build head "$head_tree" || unusable "the bench program did not build against the head"

# The web row's image, pulled once, and a snapshot of it per side (each side's own format).
if [[ " $rows " == *" web "* ]]; then
  program() { for h in aot jit; do [ -x "$work/$1/$h/embed" ] && { echo "$work/$1/$h/embed"; return; }; done; }
  any=$(program head)
  mkdir -p "$work/web-image"
  for attempt in 1 2 3; do
    "$any" web-pull "${REGRESS_WEB_IMAGE:-httpd:2.4-alpine}" "$work/web-image" && break
    [ $attempt = 3 ] && exit 1; sleep $((attempt * 10))
  done
  for side in base head; do
    mkdir -p "$work/web-$side"
    ln -s "$work/web-image/web.img" "$work/web-$side/web.img"
    prep=$(program "$side")
    "$prep" web-prepare "$work/web-$side" || unusable "the $side's web snapshot was not made"
  done
fi

run_one() { # side host row -> "TIME CPU" (CPU: the process's CPU time in ms, or the time again)
  local exe="$work/$1/$2/embed" out
  export CSLINUX_CACHE="$work/cache-$1-$2"
  case "$3" in
    first) out=$(CSLINUX_TEMPLATE=1 "$exe") ;;
    boot) out=$(CSLINUX_TEMPLATE=0 "$exe") ;;
    cpu-interp) out=$("$exe" cpu interp) ;;
    cpu-block) out=$("$exe" cpu block) ;;
    web) out=$("$exe" web "$work/web-$1") ;;
  esac
  case "$3" in
    cpu-*) echo "$out" ;;
    *) echo "${out%% *} ${out%% *}" ;;
  esac
}
median() { sort -n | awk '{a[NR]=$1} END {if (NR % 2) print a[(NR+1)/2]; else printf "%.1f\n", (a[NR/2]+a[NR/2+1])/2}'; }
pct() { awk -v b="$1" -v h="$2" 'BEGIN {printf "%+.1f", (h / b - 1) * 100}'; }
# Slower: past the threshold, and by more than 3 ms (a few-ms row's noise is a large share of it).
over() { awk -v b="$1" -v h="$2" -v t="$threshold" 'BEGIN {exit !((h / b - 1) * 100 > t && h - b > 3)}'; }

{
  echo "Base: $(describe "$base_ref"); head: $(describe "$head_ref")$([ -z "$head_ref" ] && ! git -C "$root" diff --quiet HEAD && echo ' (+ changes)'); $rid, $(nproc) cores, $runs runs each, threshold +$threshold%"
  echo
  echo "| row | host | base (ms) | head (ms) | change | CPU change | |"
  echo "| --- | --- | ---: | ---: | ---: | ---: | --- |"
} > "$work/table"

failed=0
for host in $hosts; do
  for row in $rows; do
    # A first run of each makes its boot template and warms the file cache; it is not counted.
    run_one base "$host" "$row" >/dev/null
    run_one head "$host" "$row" >/dev/null
    : > "$work/b" ; : > "$work/h"
    rounds=1 verdict=ok
    while :; do
      for _ in $(seq "$runs"); do
        run_one base "$host" "$row" >> "$work/b"
        run_one head "$host" "$row" >> "$work/h"
      done
      bt=$(cut -d' ' -f1 "$work/b" | median) ht=$(cut -d' ' -f1 "$work/h" | median)
      bc=$(cut -d' ' -f2 "$work/b" | median) hc=$(cut -d' ' -f2 "$work/h" | median)
      dt=$(pct "$bt" "$ht") dc=$(pct "$bc" "$hc")
      if over "$bt" "$ht" && over "$bc" "$hc"; then
        # Slower: confirm with a second set of runs (all runs count) before calling it.
        if [ $rounds = 1 ]; then rounds=2; continue; fi
        verdict="**slower**"; failed=1
      elif awk -v p="$dt" -v t="$threshold" 'BEGIN {exit !(p < -t)}'; then
        verdict=faster
      fi
      break
    done
    echo "| $row | $host | $bt | $ht | $dt% | $dc% | $verdict |" | tee -a "$work/table" >&2
  done
done

cat "$work/table"
[ -n "${REGRESS_OUT:-}" ] && cp "$work/table" "$REGRESS_OUT"
exit $failed
