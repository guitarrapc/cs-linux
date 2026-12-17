#!/usr/bin/env bash
# Runs the same guest workloads on cs-linux, go-linux and Rulidot (each one
# whose command is given) and on the host, and prints a Markdown table of the
# fastest of RUNS runs, in seconds, for docs/comparison/speed.md.
#
#   CSLINUX=path/to/cslinux GOLINUX=path/to/golinux RULIDOT=path/to/Rulidot.Cli \
#     scripts/bench/compare.sh [-n RUNS] [--dotnet]
#
# Each time is a whole command: boot, the workload and the stop (the "boot"
# row is a command that does nothing). The columns take turns: each round
# runs every column once. "cs-linux" is its interpreter (--jit=none; the
# CLI's default is --jit=block). With GOLINUX_JIT=1, go-linux also runs with
# its BasicBlockJIT: its CLI has no JIT flag, so GOLINUX must be built with
# scripts/bench/golinux-jit.patch (GOLINUX_JIT=block in its environment), and
# its JITs run only on arm64 Linux and macOS hosts. cs-linux and go-linux run the
# workloads in the alpine image (from public.ecr.aws: Docker Hub limits
# anonymous pulls, and go-linux asks the registry on every run); Rulidot in its own Alpine image (its default
# distro). --dotnet adds the .NET SDK rows (mcr.microsoft.com/dotnet/sdk,
# 2 GiB of guest memory): they take minutes per run. With them come the
# ASP.NET Core rows: `dotnet new web`, its build, and `dotnet run` until the
# app's first answer through a published port (-p WEB_PORT:8080), timed on
# the host by polling it with curl.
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
  COLS+=("cs-linux|$CSLINUX --jit=none --image $IMAGE -m $MEM -c")
  COLS+=("cs-linux --jit=block|$CSLINUX --jit=block --image $IMAGE -m $MEM -c")
fi
[ -n "${GOLINUX:-}" ] && COLS+=("go-linux|$GOLINUX run -m $MEM $IMAGE sh -c")
[ -n "${GOLINUX:-}" ] && [ "${GOLINUX_JIT:-}" = 1 ] &&
  COLS+=("go-linux BasicBlockJIT|env GOLINUX_JIT=block $GOLINUX run -m $MEM $IMAGE sh -c")
[ -n "${RULIDOT:-}" ] && COLS+=("Rulidot|$RULIDOT --mem $MEM --no-net --exec")
COLS+=("host|sh -c")

now() { date +%s.%N; }
err=$(mktemp)
trap 'rm -f "$err"' EXIT

# once PREFIX CMD: the time of one run (FAIL if it fails).
once() {
  local prefix="$1" cmd="$2" s e
  s=$(now)
  # One retry: go-linux asks the registry on every run, which may refuse.
  if ! $prefix "$cmd" >/dev/null 2>"$err"; then
    s=$(now)
    if ! $prefix "$cmd" >/dev/null 2>"$err"; then
      echo "$prefix: $(tail -1 "$err")" >&2
      echo "FAIL"; return
    fi
  fi
  e=$(now)
  awk "BEGIN { printf \"%.2f\", $e - $s }"
}

# Warm-up: images pulled and converted, kernels compiled, caches filled.
for col in "${COLS[@]}"; do
  ${col#*|} true >/dev/null 2>&1 || true
done

header="| |"; rule="| --- |"
for col in "${COLS[@]}"; do header+=" ${col%%|*} |"; rule+=" --- |"; done
echo "$header"
echo "$rule"
# Each row: RUNS rounds, every column once a round; the fastest run of each
# (FAIL if every run failed: go-linux's registry requests may be refused).
for w in "${ORDER[@]}"; do
  MIN=()
  for _ in $(seq "$RUNS"); do
    for c in "${!COLS[@]}"; do
      t=$(once "${COLS[$c]#*|}" "${WORK[$w]}")
      [ "$t" = FAIL ] && continue
      if [ -z "${MIN[$c]:-}" ] || awk "BEGIN { exit !($t < ${MIN[$c]}) }"; then MIN[$c]=$t; fi
    done
  done
  label="LABEL_$w"
  row="| ${!label} |"
  for c in "${!COLS[@]}"; do row+=" ${MIN[$c]:-FAIL} |"; done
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
    DCOLS+=("cs-linux|$CSLINUX --jit=none --image $SDK -m 2048 -c")
    DCOLS+=("cs-linux --jit=block|$CSLINUX --jit=block --image $SDK -m 2048 -c")
  fi
  [ -n "${GOLINUX:-}" ] && DCOLS+=("go-linux|$GOLINUX run -m 2048 $SDK sh -c")
  [ -n "${GOLINUX:-}" ] && [ "${GOLINUX_JIT:-}" = 1 ] &&
    DCOLS+=("go-linux BasicBlockJIT|env GOLINUX_JIT=block $GOLINUX run -m 2048 $SDK sh -c")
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

  # ASP.NET Core: the guest prints its step times, then runs the app; the host
  # times `dotnet run` from that point to the first answer on the published
  # port, then one more request.
  WEB_PORT="${WEB_PORT:-18080}"
  web() {
    local port="$1" prefix="$2" log pid start="" s e i
    log=$(mktemp)
    local g='cd "$(mktemp -d)" && export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 ASPNETCORE_URLS=http://0.0.0.0:'"$port"' &&
t() { s=$(date +%s.%N); "$@" >/dev/null 2>&1 || { echo FAIL; return 1; }; e=$(date +%s.%N); awk "BEGIN { printf \"%.1f\\n\", $e - $s }"; } &&
t dotnet new web -o app && cd app && t dotnet build && echo run && exec dotnet run --no-build --no-launch-profile'
    $prefix "$g" >"$log" 2>/dev/null &
    pid=$!
    while kill -0 "$pid" 2>/dev/null; do
      if [ -z "$start" ] && grep -qx run "$log"; then start=$(now); fi
      if [ -n "$start" ] && curl -sf -m 5 -o /dev/null "http://127.0.0.1:$WEB_PORT/"; then
        e=$(now)
        sed -n 1,2p "$log"
        awk "BEGIN { printf \"%.1f\\n\", $e - $start }"
        s=$(now); curl -sf -m 10 -o /dev/null "http://127.0.0.1:$WEB_PORT/" || true; e=$(now)
        awk "BEGIN { printf \"%.3f\\n\", $e - $s }"
        break
      fi
      sleep 0.5
    done
    kill "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
    rm -f "$log"
  }
  wnames=('`dotnet new web`' '`dotnet build` (web)' '`dotnet run` to the first response' 'a later request')
  WCOLS=()
  if [ -n "${CSLINUX:-}" ]; then
    WCOLS+=("cs-linux|8080|$CSLINUX --jit=none --image $SDK -m 2048 -p $WEB_PORT:8080 -c")
    WCOLS+=("cs-linux --jit=block|8080|$CSLINUX --jit=block --image $SDK -m 2048 -p $WEB_PORT:8080 -c")
    # Roslyn compiles on several threads: the SMP kernel, one guest CPU per host core (at most 4).
    cpus=$(nproc); [ "$cpus" -gt 4 ] && cpus=4
    [ "$cpus" -gt 1 ] && WCOLS+=("cs-linux --jit=block --cpus $cpus|8080|$CSLINUX --jit=block --cpus $cpus --image $SDK -m 2048 -p $WEB_PORT:8080 -c")
  fi
  [ -n "${GOLINUX:-}" ] && WCOLS+=("go-linux|8080|$GOLINUX run -m 2048 -p $WEB_PORT:8080 $SDK sh -c")
  [ -n "${GOLINUX:-}" ] && [ "${GOLINUX_JIT:-}" = 1 ] &&
    WCOLS+=("go-linux BasicBlockJIT|8080|env GOLINUX_JIT=block $GOLINUX run -m 2048 -p $WEB_PORT:8080 $SDK sh -c")
  command -v dotnet >/dev/null && WCOLS+=("host|$WEB_PORT|bash -c")
  echo
  header="| |"; rule="| --- |"
  for col in "${WCOLS[@]}"; do header+=" ${col%%|*} |"; rule+=" --- |"; done
  echo "$header"
  echo "$rule"
  i=0
  for col in "${WCOLS[@]}"; do
    rest="${col#*|}"
    mapfile -t out < <(web "${rest%%|*}" "${rest#*|}")
    for k in 0 1 2 3; do RES[$i,$k]="${out[$k]:-FAIL}"; done
    i=$((i + 1))
  done
  for k in 0 1 2 3; do
    row="| ${wnames[$k]} |"
    for ((c = 0; c < i; c++)); do row+=" ${RES[$c,$k]} |"; done
    echo "$row"
  done
fi
