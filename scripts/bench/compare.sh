#!/usr/bin/env bash
# Runs the same guest workloads on cs-linux, go-linux and Rulidot (each one
# whose command is given) and on the host, and prints a Markdown table of the
# fastest of RUNS runs, in seconds, for docs/comparison/speed.md.
#
#   CSLINUX=path/to/cslinux GOLINUX=path/to/golinux RULIDOT=path/to/Rulidot.Cli \
#     scripts/bench/compare.sh [-n RUNS] [--dotnet]
#
# Each time is a whole command: boot, the workload and the stop (the "boot"
# row is a command that does nothing). cs-linux and go-linux run the
# workloads in the alpine image (from public.ecr.aws: Docker Hub limits
# anonymous pulls, and go-linux asks the registry on every run); Rulidot in its own Alpine image (its default
# distro). --dotnet adds the .NET SDK rows (mcr.microsoft.com/dotnet/sdk,
# 2 GiB of guest memory): they take minutes per run.
set -euo pipefail

RUNS=3
DOTNET=0
while [ $# -gt 0 ]; do
  case "$1" in
    -n) RUNS="$2"; shift 2 ;;
    --dotnet) DOTNET=1; shift ;;
    *) echo "usage: $0 [-n RUNS] [--dotnet]" >&2; exit 2 ;;
  esac
done

IMAGE="${BENCH_IMAGE:-public.ecr.aws/docker/library/alpine:3.22}"
SDK="${BENCH_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:11.0}"
MEM=512

declare -A WORK=(
  [boot]='true'
  [loop]='i=0; while [ $i -lt 100000 ]; do i=$((i+1)); done'
  [sha256]='dd if=/dev/zero bs=1M count=32 2>/dev/null | sha256sum >/dev/null'
  [gzip]='seq 1000000 | gzip | gunzip | wc -l >/dev/null'
)
ORDER=(boot loop sha256 gzip)
LABEL_boot='boot (`true`)'
LABEL_loop='shell loop, 100,000 iterations'
LABEL_sha256='`dd 32M \| sha256sum`'
LABEL_gzip='`seq 1000000 \| gzip \| gunzip`'

# The commands, one per column: "name|command prefix" where the workload is
# appended as one argument.
COLS=()
if [ -n "${CSLINUX:-}" ]; then
  COLS+=("cs-linux|$CSLINUX --image $IMAGE -m $MEM -c")
  COLS+=("cs-linux --jit=block|$CSLINUX --jit=block --image $IMAGE -m $MEM -c")
fi
[ -n "${GOLINUX:-}" ] && COLS+=("go-linux|$GOLINUX run -m $MEM $IMAGE sh -c")
[ -n "${RULIDOT:-}" ] && COLS+=("Rulidot|$RULIDOT --mem $MEM --no-net --exec")
COLS+=("host|sh -c")

now() { date +%s.%N; }
err=$(mktemp)
trap 'rm -f "$err"' EXIT

# best PREFIX CMD: the fastest of RUNS runs (FAIL if one fails).
best() {
  local prefix="$1" cmd="$2" min="" s e t
  for _ in $(seq "$RUNS"); do
    s=$(now)
    # One retry: go-linux asks the registry on every run, which may refuse.
    if ! $prefix "$cmd" >/dev/null 2>"$err"; then
      s=$(now)
      if ! $prefix "$cmd" >/dev/null 2>"$err"; then
        echo "${prefix%% *}: $(tail -1 "$err")" >&2
        echo "FAIL"; return
      fi
    fi
    e=$(now)
    t=$(awk "BEGIN { printf \"%.2f\", $e - $s }")
    if [ -z "$min" ] || awk "BEGIN { exit !($t < $min) }"; then min=$t; fi
  done
  echo "$min"
}

# Warm-up: images pulled and converted, kernels compiled, caches filled.
for col in "${COLS[@]}"; do
  ${col#*|} true >/dev/null 2>&1 || true
done

header="| |"; rule="| --- |"
for col in "${COLS[@]}"; do header+=" ${col%%|*} |"; rule+=" --- |"; done
echo "$header"
echo "$rule"
for w in "${ORDER[@]}"; do
  label="LABEL_$w"
  row="| ${!label} |"
  for col in "${COLS[@]}"; do row+=" $(best "${col#*|}" "${WORK[$w]}") |"; done
  echo "$row"
done

if [ "$DOTNET" = 1 ]; then
  # One machine per tool: the SDK's steps in sequence, each timed in the guest.
  steps='cd "$(mktemp -d)" && export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 &&
t() { s=$(date +%s.%N); "$@" >/dev/null 2>&1 || { echo "$1 FAIL"; return; }; e=$(date +%s.%N); awk "BEGIN { printf \"%.1f\\n\", $e - $s }"; } &&
t dotnet --version && t dotnet new console -o app && cd app && t dotnet build && t dotnet run'
  names=('`dotnet --version`' '`dotnet new console`' '`dotnet build`' '`dotnet run`')
  declare -A RES
  DCOLS=()
  if [ -n "${CSLINUX:-}" ]; then
    DCOLS+=("cs-linux|$CSLINUX --image $SDK -m 2048 -c")
    DCOLS+=("cs-linux --jit=block|$CSLINUX --jit=block --image $SDK -m 2048 -c")
  fi
  [ -n "${GOLINUX:-}" ] && DCOLS+=("go-linux|$GOLINUX run -m 2048 $SDK sh -c")
  command -v dotnet >/dev/null && DCOLS+=("host|bash -c")
  echo
  header="| |"; rule="| --- |"
  for col in "${DCOLS[@]}"; do header+=" ${col%%|*} |"; rule+=" --- |"; done
  echo "$header"
  echo "$rule"
  i=0
  for col in "${DCOLS[@]}"; do
    mapfile -t out < <(${col#*|} "$steps" 2>/dev/null || true)
    for k in 0 1 2 3; do RES[$i,$k]="${out[$k]:-FAIL}"; done
    i=$((i + 1))
  done
  for k in 0 1 2 3; do
    row="| ${names[$k]} |"
    for ((c = 0; c < i; c++)); do row+=" ${RES[$c,$k]} |"; done
    echo "$row"
  done
fi
