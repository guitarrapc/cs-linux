#!/usr/bin/env bash
# Time to the first result of a machine embedded in a program (scripts/bench/embed): a new
# machine of the base system, its first command's output, and a second command, one machine per
# process, as a function's cold start runs it. Prints a Markdown table of medians of RUNS
# processes, in milliseconds: measured in the program from its main, and the whole process
# (the runtime's own start included).
#
#   [GOLINUX_SRC=path/to/go-linux] scripts/bench/embed.sh [-n RUNS]
#
# Rows: cs-linux NativeAOT and under the JIT (dotnet run's form: the published IL, with the
# package's ReadyToRun CsLinux.Core where it has one), each from a
# boot template (the default; made by an untimed first run) and booting (CSLINUX_TEMPLATE=0);
# go-linux, built against GOLINUX_SRC, when it is given.
set -euo pipefail

RUNS=5
while [ $# -gt 0 ]; do
  case "$1" in
    -n) RUNS="$2"; shift 2 ;;
    *) echo "usage: $0 [-n RUNS]" >&2; exit 2 ;;
  esac
done

here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export CSLINUX_CACHE="$work/cache"
rid=$(dotnet --info | sed -n 's/^ *RID: *//p' | head -1)

dotnet publish "$here/embed/cs" -c Release -r "$rid" -p:PublishAot=true -o "$work/aot" >&2
dotnet publish "$here/embed/cs" -c Release -r "$rid" --self-contained false -o "$work/jit" >&2
# The CsLinux package carries CsLinux.Core compiled ahead of time (ReadyToRun) for linux-x64 and
# linux-arm64, which an app under the JIT loads in place of the IL: the program gets the same.
case "$rid" in
  linux-x64|linux-arm64)
    dotnet publish "$here/../../src/CsLinux.Core" -c Release -r "$rid" --self-contained false -p:PublishReadyToRun=true -o "$work/core-r2r" >&2
    cp "$work/core-r2r/CsLinux.Core.dll" "$work/jit/" ;;
esac
rows=("cs-linux NativeAOT|$work/aot/embed" "cs-linux JIT|$work/jit/embed")
if [ -n "${GOLINUX_SRC:-}" ]; then
  mkdir -p "$work/go" && cp "$here/embed/go/main.go" "$work/go/"
  (cd "$work/go" && go mod init golinuxembed >/dev/null 2>&1 &&
    go mod edit -replace "github.com/goccy/go-linux=$GOLINUX_SRC" &&
    go get github.com/goccy/go-linux >&2 && go mod tidy >&2 && go build -o embed .) >&2
  rows+=("go-linux|$work/go/embed")
fi

now() { date +%s%N; }
median() { sort -n | awk '{a[NR]=$1} END {if (NR % 2) print a[(NR+1)/2]; else printf "%.1f\n", (a[NR/2]+a[NR/2+1])/2}'; }

echo "| program | start | first result (in program) | whole process | second command |"
echo "| --- | --- | ---: | ---: | ---: |"
for row in "${rows[@]}"; do
  name=${row%%|*} cmd=${row#*|}
  modes=("from a template|1" "boots|0")
  [[ $name == go-linux ]] && modes=("boots|-")
  for mode in "${modes[@]}"; do
    label=${mode%%|*} t=${mode#*|}
    # The first run of a kind makes its template; the times are of the runs after it.
    [ "$t" = 1 ] && CSLINUX_TEMPLATE=1 "$cmd" >/dev/null
    : > "$work/first" ; : > "$work/second" ; : > "$work/wall"
    for _ in $(seq "$RUNS"); do
      s=$(now)
      out=$(CSLINUX_TEMPLATE=${t/-/1} "$cmd")
      e=$(now)
      echo "${out%% *}" >> "$work/first"
      echo "${out##* }" >> "$work/second"
      echo $(( (e - s) / 1000000 )) >> "$work/wall"
    done
    echo "| $name | $label | $(median < "$work/first") | $(median < "$work/wall") | $(median < "$work/second") |"
  done
done
