#!/usr/bin/env bash
# Runs the same guest workloads on cs-linux, go-linux, Rulidot and kakuji (each
# one whose command is given), each with its engines, and on the host, and prints
# Markdown tables of the fastest of RUNS runs, in seconds, for
# docs/comparison/speed.md.
#
#   CSLINUX=path/to/cslinux GOLINUX=path/to/golinux RULIDOT=path/to/rulic KAKUJI=path/to/kakuji \
#     scripts/bench/compare.sh [-n RUNS] [--dotnet] [--node] [--python] [--openssl]
#
# Columns, where the tool is given:
#   cs-linux interpreter / JIT     --jit=none / --jit=block
#   cs-linux hypervisor            --hypervisor, with CSLINUX_HV=1 (macOS on Apple silicon, or
#                                  Linux arm64 with a writable /dev/kvm)
#   cs-linux JIT, NAME=VALUE       --jit=block with CSLINUX_B="NAME=VALUE ..." in its environment
#                                  (the web rows also get a --cpus N column with it)
#   go-linux interpreter / JIT     its CLI / its BasicBlockJIT, with GOLINUX_JIT=1: its CLI
#                                  has no JIT flag, so GOLINUX must be built with
#                                  scripts/bench/golinux-jit.patch (reads GOLINUX_JIT=block);
#                                  its JITs run only on arm64 Linux and macOS hosts
#   Rulidot interpreter / JIT      rulic (its docker-like CLI) with RULIDOT_CPU_BACKEND=none /
#                                  its default engine
#   Rulidot hypervisor             RULIDOT_HYPERVISOR=required, with RULIDOT_HV=1 (KVM on
#                                  Linux x64, Hypervisor.framework on macOS, WHP on Windows)
#   kakuji interpreter             kakuji run (its only engine: an interpreter in Rust)
#
# Each time is a whole command: boot, the workload and the stop (the "boot"
# row is a command that does nothing). The columns take turns: each round
# runs every column once. Every tool runs the workloads in the same alpine
# image (from public.ecr.aws: Docker Hub limits anonymous pulls, and go-linux
# asks the registry on every run). --dotnet adds the .NET SDK rows
# (mcr.microsoft.com/dotnet/sdk, 2 GiB of guest memory): they take minutes
# per run. With them come the ASP.NET Core rows: `dotnet new web`, its build,
# and `dotnet run` until the app's first answer through a published port
# (-p WEB_PORT:8080), timed on the host by polling it with curl.
# --python adds CPython's start and its recursive fib(30), --openssl the MB/s of
# OpenSSL's own `openssl speed` (hashes and AES-GCM, with the CPU's instructions
# for them and with NEON alone). Both use python:3.14-slim, which has the openssl
# command, so the machines need no network.
set -euo pipefail

RUNS=3
DOTNET=0
NODE=0
PYTHON=0
OPENSSL=0
while [ $# -gt 0 ]; do
  case "$1" in
    -n) RUNS="$2"; shift 2 ;;
    --dotnet) DOTNET=1; shift ;;
    --node) NODE=1; shift ;;
    --python) PYTHON=1; shift ;;
    --openssl) OPENSSL=1; shift ;;
    *) echo "usage: $0 [-n RUNS] [--dotnet] [--node] [--python] [--openssl]" >&2; exit 2 ;;
  esac
done

IMAGE="${BENCH_IMAGE:-public.ecr.aws/docker/library/alpine:3.22}"
SDK="${BENCH_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:11.0}"
NODE_IMAGE="${BENCH_NODE_IMAGE:-public.ecr.aws/docker/library/node:22-alpine}"
PYTHON_IMAGE="${BENCH_PYTHON_IMAGE:-public.ecr.aws/docker/library/python:3.14-slim}"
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
WORK[node_start]='node -e 0'
WORK[node_loop]='node -e "let s=0; for (let i = 0; i < 3e7; i++) s += i % 7"'
WORK[node_json]='node -e "const a=[]; for (let i = 0; i < 300000; i++) a.push({k: \"x\" + i, v: i}); JSON.parse(JSON.stringify(a)).sort((x, y) => y.v - x.v)"'
NODE_ORDER=(node_start node_loop node_json)
LABEL_node_start='`node -e 0`'
LABEL_node_loop='node loop, 3e7 iterations'
LABEL_node_json='node: 300k objects to JSON and back, sorted'

WORK[python_start]='python3 -c 0'
WORK[python_fib]='python3 -c "
def fib(n):
    return n if n < 2 else fib(n - 1) + fib(n - 2)
assert fib(30) == 832040"'
PYTHON_ORDER=(python_start python_fib)
LABEL_python_start='`python3 -c 0`'
LABEL_python_fib='CPython, recursive `fib(30)`'

# cols IMAGE MEM [PORT]: the commands, one per column, into COLS, as
# "name|command prefix" where the workload is appended as one argument (with
# PORT, the guest's port 8080 is published on the host's PORT).
cols() {
  local img="$1" mem="$2" port="${3:-}" cp="" gp="" rp="" kp=""
  [ -n "$port" ] && { cp="-p $port:8080"; gp="-p $port:8080"; rp="-p $port:8080"; kp="--port $port=8080"; }
  COLS=()
  if [ -n "${CSLINUX:-}" ]; then
    COLS+=("cs-linux interpreter|$CSLINUX --jit=none --image $img -m $mem $cp -c")
    COLS+=("cs-linux JIT|$CSLINUX --jit=block --image $img -m $mem $cp -c")
    # CSLINUX_B: NAME=VALUE pairs for a second JIT column, on the same machine and in the
    # same rounds (an A/B of an experiment switch).
    [ -n "${CSLINUX_B:-}" ] &&
      COLS+=("cs-linux JIT, $CSLINUX_B|env $CSLINUX_B $CSLINUX --jit=block --image $img -m $mem $cp -c")
    [ "${CSLINUX_HV:-}" = 1 ] &&
      COLS+=("cs-linux hypervisor|$CSLINUX --hypervisor --image $img -m $mem $cp -c")
  fi
  if [ -n "${GOLINUX:-}" ]; then
    COLS+=("go-linux interpreter|$GOLINUX run -m $mem $gp $img sh -c")
    [ "${GOLINUX_JIT:-}" = 1 ] &&
      COLS+=("go-linux JIT|env GOLINUX_JIT=block $GOLINUX run -m $mem $gp $img sh -c")
  fi
  if [ -n "${RULIDOT:-}" ]; then
    COLS+=("Rulidot interpreter|env RULIDOT_CPU_BACKEND=none $RULIDOT run --rm -m ${mem}m $rp $img sh -c")
    COLS+=("Rulidot JIT|$RULIDOT run --rm -m ${mem}m $rp $img sh -c")
    [ "${RULIDOT_HV:-}" = 1 ] &&
      COLS+=("Rulidot hypervisor|env RULIDOT_HYPERVISOR=required $RULIDOT run --rm -m ${mem}m $rp $img sh -c")
  fi
  if [ -n "${KAKUJI:-}" ]; then
    COLS+=("kakuji interpreter|$KAKUJI run --memory ${mem}M $kp --image $img sh -c")
  fi
  return 0
}
cols "$IMAGE" "$MEM"
COLS+=("host|sh -c")

# macOS's date has no %N.
if [ "$(date +%N)" = N ]; then now() { perl -MTime::HiRes=time -e 'printf "%.6f\n", time'; }; else now() { date +%s.%N; }; fi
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

# table ROW...: the rows' times, a column for each of COLS.
table() {
  local header="| |" rule="| --- |" w c t label row
  for col in "${COLS[@]}"; do header+=" ${col%%|*} |"; rule+=" --- |"; done
  echo "$header"
  echo "$rule"
  # Each row: RUNS rounds, every column once a round; the fastest run of each
  # (FAIL if every run failed: go-linux's registry requests may be refused).
  for w in "$@"; do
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
}
table "${ORDER[@]}"

if [ "$NODE" = 1 ]; then
  cols "$NODE_IMAGE" 1024
  command -v node >/dev/null && COLS+=("host|sh -c")
  for col in "${COLS[@]}"; do ${col#*|} true >/dev/null 2>&1 || true; done
  echo
  table "${NODE_ORDER[@]}"
fi

if [ "$PYTHON" = 1 ]; then
  cols "$PYTHON_IMAGE" 512
  command -v python3 >/dev/null && COLS+=("host|sh -c")
  for col in "${COLS[@]}"; do ${col#*|} true >/dev/null 2>&1 || true; done
  echo
  table "${PYTHON_ORDER[@]}"
fi

if [ "$OPENSSL" = 1 ]; then
  # One machine per tool and round, which runs every row; the fastest of RUNS rounds. The speed
  # is by the clock (-elapsed: openssl's default divides by the guest's processor time). Without
  # OPENSSL_armcap openssl takes the instructions the guest's CPU has; 1 is NEON alone (an empty
  # value would read as 0, no NEON either). An x64 host reads another variable, and its rows for
  # NEON alone are left out.
  onames=(sha256 sha512 sha1 aes-128-gcm)
  speed='for cap in "" 1; do for a in '"${onames[*]}"'; do
env ${cap:+OPENSSL_armcap=$cap} openssl speed -mr -elapsed -seconds 2 -bytes 16384 -evp $a 2>/dev/null |
  awk -F: "/^\\+F:/ { v = \$4 } END { print v == \"\" ? \"FAIL\" : sprintf(\"%.0f\", v / 1000000) }"
done; done'
  cols "$PYTHON_IMAGE" 512
  command -v openssl >/dev/null && COLS+=("host|sh -c")
  declare -A MB
  for col in "${COLS[@]}"; do ${col#*|} true >/dev/null 2>&1 || true; done
  for _ in $(seq "$RUNS"); do
    for c in "${!COLS[@]}"; do
      mapfile -t out < <(${COLS[$c]#*|} "$speed" 2>/dev/null || true)
      for ((k = 0; k < 2 * ${#onames[@]}; k++)); do
        v="${out[$k]:-FAIL}"
        [ "$v" = FAIL ] && continue
        if [ -z "${MB[$c,$k]:-}" ] || [ "$v" -gt "${MB[$c,$k]}" ]; then MB[$c,$k]=$v; fi
      done
    done
  done
  echo
  header="| MB/s |"; rule="| --- |"
  for col in "${COLS[@]}"; do header+=" ${col%%|*} |"; rule+=" --- |"; done
  echo "$header"
  echo "$rule"
  for ((k = 0; k < 2 * ${#onames[@]}; k++)); do
    row="| \`openssl speed\` ${onames[$((k % ${#onames[@]}))]}"
    [ "$k" -ge "${#onames[@]}" ] && row+=", NEON alone"
    row+=" |"
    for c in "${!COLS[@]}"; do
      if [ "${COLS[$c]%%|*}" = host ] && [ "$k" -ge "${#onames[@]}" ] && [ "$(uname -m)" = x86_64 ]; then
        row+=" - |"
      else
        row+=" ${MB[$c,$k]:-FAIL} |"
      fi
    done
    echo "$row"
  done
fi

if [ "$DOTNET" = 1 ]; then
  # One machine per tool: the SDK's steps in sequence, each timed in the guest.
  steps='cd "$(mktemp -d)" && export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 &&
t() { s=$(date +%s.%N); "$@" >/dev/null 2>&1 || { echo "$1 FAIL"; return; }; e=$(date +%s.%N); awk "BEGIN { printf \"%.1f\\n\", $e - $s }"; } &&
t dotnet --version && t dotnet new console -o app && cd app && t dotnet build && t dotnet run'
  names=('`dotnet --version`' '`dotnet new console`' '`dotnet build`' '`dotnet run`')
  declare -A RES
  cols "$SDK" 2048
  DCOLS=("${COLS[@]}")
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
  cols "$SDK" 2048 "$WEB_PORT"
  WCOLS=()
  for col in "${COLS[@]}"; do WCOLS+=("${col%%|*}|8080|${col#*|}"); done
  if [ -n "${CSLINUX:-}" ]; then
    # Roslyn compiles on several threads: the SMP kernel, one guest CPU per host core (at most 4).
    cpus=$(nproc 2>/dev/null || sysctl -n hw.ncpu); [ "$cpus" -gt 4 ] && cpus=4
    [ "$cpus" -gt 1 ] && WCOLS+=("cs-linux JIT --cpus $cpus|8080|$CSLINUX --jit=block --cpus $cpus --image $SDK -m 2048 -p $WEB_PORT:8080 -c")
    [ "$cpus" -gt 1 ] && [ -n "${CSLINUX_B:-}" ] &&
      WCOLS+=("cs-linux JIT --cpus $cpus, $CSLINUX_B|8080|env $CSLINUX_B $CSLINUX --jit=block --cpus $cpus --image $SDK -m 2048 -p $WEB_PORT:8080 -c")
  fi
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
