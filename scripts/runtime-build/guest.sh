#!/bin/sh
# The guest side of scripts/runtime-build.sh (Debian, as root): installs dotnet/runtime's Linux build
# requirements, clones it onto the disk at /dev/wdb and builds the given subsets with its build.sh.
#   guest.sh <git ref> <subsets> [build.sh arguments...]
set -eu
ref=$1; subsets=$2; shift 2
dir=$(dirname "$0")
[ -f "$dir/ca.crt" ] && export GIT_SSL_CAINFO="$dir/ca.crt" SSL_CERT_FILE="$dir/ca.crt"
now() { date +%s; }
step() { echo "runtime-build: $*"; }

mkdir -p /w && mount /dev/wdb /w
# The root is an overlay kept in memory (4 GiB at most, no swap). The toolchain apt installs
# (clang, llvm, lld, cmake: about 900 MB) would stay in that memory for the whole build and left too
# little for libs.oob's MSBuild (killed for memory), so /usr gets its own overlay with its changes
# on the disk.
mkdir -p /w/sys/usr /w/sys/usr.work
mount -t overlay overlay -o lowerdir=/usr,upperdir=/w/sys/usr,workdir=/w/sys/usr.work /usr

step "apt-get install"
t=$(now)
apt-get update >/dev/null 2>&1
apt-get install -y --no-install-recommends cmake llvm lld clang build-essential python-is-python3 curl git \
  libicu-dev liblttng-ust-dev libssl-dev libkrb5-dev ninja-build cpio zlib1g-dev ca-certificates procps >/dev/null 2>&1
# The root overlay is memory: drop the downloaded packages and lists.
apt-get clean && rm -rf /var/lib/apt/lists/*
echo "apt-get install: $(( $(now) - t )) s"

# NuGet's package folder (several GB) and temporary files go on the disk too.
mkdir -p /w/nuget /w/tmp
export NUGET_PACKAGES=/w/nuget TMPDIR=/w/tmp
cd /w
if [ ! -d runtime ]; then
  step "git clone dotnet/runtime $ref"
  t=$(now)
  git init -q runtime && cd runtime
  git remote add origin https://github.com/dotnet/runtime
  git fetch -q --depth 1 origin "$ref" && git -c advice.detachedHead=false checkout -q FETCH_HEAD
  echo "git clone: $(( $(now) - t )) s"
  cd /w
fi
cd runtime && git log --oneline -1

# A watchdog for hangs: every 5 minutes every thread's state and the syscall it waits in (futex,
# read, epoll) to /w/ps.log, synced so that the host can read it after a timeout kills the
# guest (.github/workflows/runtime-build.yml prints the last snapshots).
(while sleep 300; do
  { echo "== $(date +%s) loadavg $(cat /proc/loadavg)"
    ps -eLo pid,tid,ppid,stat,etime,time,rss,comm 2>&1 | awk '$1 != 2 && $3 != 2' || ls /proc
    # The guest kernel has no wchan; /proc/<pid>/task/<tid>/syscall gives the syscall a thread
    # waits in with its arguments (arm64 numbers: 98 futex, 63 read, 22 epoll_pwait, 73 ppoll,
    # 260 wait4), "running" if it runs. Kernel threads (-1) are left out.
    echo "-- pid/tid state comm: syscall args"
    for t in /proc/[0-9]*/task/[0-9]*; do
      c=$(cat "$t/syscall" 2>/dev/null) || continue
      case $c in ""|-1*) continue ;; esac
      echo "${t#/proc/} $(cut -d' ' -f3 "$t/stat" 2>/dev/null) $(cat "$t/comm" 2>/dev/null): $c"
    done; } >> /w/ps.log
  sync /w/ps.log 2>/dev/null || sync
done) &
dog=$!

# The guest has at most 4 GiB and no swap. NuGet's static graph restore of a whole subset list
# loads every project at once and was killed (exit 137) for clr+libs, so the subsets are built one
# after another, and .NET processes are asked to keep their heaps small.
export DOTNET_GCConserveMemory=7 DOTNET_gcServer=0 DOTNET_CLI_TELEMETRY_OPTOUT=1
(low=999999; while :; do a=$(awk '/MemAvailable/ {print int($2/1024)}' /proc/meminfo)
  [ "$a" -lt "$low" ] && low=$a && echo "$low" > /w/memlow; sleep 10; done) &
mon=$!
code=0
: > /w/build.log
# clr and libs are expanded to their parts (eng/Subsets.props) for the same reason: built as one,
# MSBuild compiles managed projects while the native build links, and ld.lld was killed for memory.
expand() {
  case $1 in
    clr) echo clr.native clr.corelib clr.tools clr.nativecorelib clr.packages clr.nativeaotlibs clr.crossarchtools host.native ;;
    libs) echo libs.native libs.sfx libs.oob libs.pretest ;;
    *) echo "$1" ;;
  esac
}
parts=$(for s in $(echo "$subsets" | tr '+' ' '); do expand "$s"; done)
for s in $parts; do
  step "build.sh -subset $s $*"
  t=$(now)
  set +e
  # Managed parts: fewer MSBuild nodes and none that outlive the part. libs.oob runs ApiCompat
  # inside the main MSBuild process (1.6 GB), which was killed for memory with 4 and with 3 nodes.
  case $s in *.native) m="" ;; libs.oob) m="/m:1" ;; *) m="/m:3" ;; esac
  from=$(( $(wc -l < /w/build.log) + 1 ))
  # -bl: artifacts/log/<config>/Build.binlog, overwritten by each part (the failed one is kept).
  ./build.sh -subset "$s" "$@" -bl /nr:false $m >> /w/build.log 2>&1
  code=$?
  set -e
  echo "build.sh -subset $s: $(( $(now) - t )) s, exit $code, lowest MemAvailable $(cat /w/memlow 2>/dev/null) MB"
  pkill -f "MSBuild.dll|VBCSCompiler" 2>/dev/null || true
  [ "$code" = 0 ] || break
done
kill "$mon" 2>/dev/null || true
# The failure report reads only the failed part's lines (build.log holds every part).
[ "$code" = 0 ] || tail -n "+$from" /w/build.log > /w/part.log
if [ "$code" != 0 ]; then
  # The last watchdog snapshot shows what was still running or blocked.
  awk '/^== /{n=NR} {l[NR]=$0} END{for(i=n;i<=NR;i++) print l[i]}' /w/ps.log 2>/dev/null | head -150 || true
  dmesg 2>/dev/null | grep -i -E "killed process|out of memory|segfault|traps:|unhandled" | tail -10 || true
  # The OOM killer's task table (rss in 4 KiB pages) shows which processes held the memory.
  dmesg 2>/dev/null | sed -n '/invoked oom-killer/,/Killed process/p' | grep -E "\] \[ *[0-9]+\]|\[ *pid *\]" | tail -40 || true
  # Crashed processes (MSBuild nodes, the compiler server, ILLink) leave no "error" line.
  grep -a -n -E "Unhandled exception|Fatal error|Segmentation fault|core dumped|exited with code|MSB4166|terminated unexpectedly|Aborted" /w/part.log | head -20 || true
  # A crashed compiler (clang, lld) prints its own stack dump: what it was doing and where.
  grep -a -n -A30 "Stack dump:\|PLEASE submit a bug report" /w/part.log | grep -a -v "Program arguments" | cut -c1-300 | head -80 || true
fi
if [ "$code" != 0 ]; then
  # The first errors with what led to them (NuGet's retries name the URL), without stack frames.
  grep -a -n -E "error|Retrying|NU1[0-9]{3}|NU3[0-9]{3}|Failed to build|Build FAILED" /w/part.log | grep -v -E "^[0-9]+: +at " | head -60 || true
  first=$(grep -a -n -m1 -E "error" /w/part.log | cut -d: -f1)
  [ -n "$first" ] && sed -n "$(( first > 20 ? first - 20 : 1 )),$(( first + 10 ))p" /w/part.log
fi
tail -15 /w/build.log
find artifacts/bin -maxdepth 3 -type d | head -20
# The tests of the libraries named in $dir/tests (scripts/runtime-build.sh: CSLINUX_RUNTIME_TESTS),
# each with its own log; the summary lines show what ran and failed.
if [ "$code" = 0 ] && [ -s "$dir/tests" ]; then
  for lib in $(cat "$dir/tests"); do
    proj=$(find "src/libraries/$lib/tests" -name "$lib.Tests.csproj" 2>/dev/null | head -1)
    [ -n "$proj" ] || { echo "runtime-test $lib: no $lib.Tests.csproj"; code=1; continue; }
    step "test $lib"
    t=$(now)
    set +e
    ./dotnet.sh build "$proj" -c Release /t:Test /m:2 /nr:false > "/w/test-$lib.log" 2>&1
    tc=$?
    set -e
    pkill -f "MSBuild.dll|VBCSCompiler" 2>/dev/null || true
    echo "runtime-test $lib: $(( $(now) - t )) s, exit $tc"
    grep -a -E "Total: [0-9]+|Tests run:|\[FAIL\]|error :" "/w/test-$lib.log" | grep -v -E "^ +at " | head -30 || true
    # A failed test's message and the top of its stack (xunit prints them under the [FAIL] line).
    [ "$tc" = 0 ] || grep -a -A30 "\[FAIL\]" "/w/test-$lib.log" | cut -c1-300 | head -150 || true
    [ "$tc" = 0 ] || { tail -20 "/w/test-$lib.log"; code=1; }
  done
fi
# The logs for the workflow's artifact (.github/workflows/runtime-build.yml reads the disk image):
# MSBuild's binary logs name the failing task even when the console log has no error line.
mkdir -p /w/logs
cp /w/*.log /w/logs/ 2>/dev/null || true
cp -r artifacts/log /w/logs/msbuild 2>/dev/null || true
kill "$dog" 2>/dev/null || true
# MSBuild's and the compiler servers' processes keep files open on the disk.
[ -x .dotnet/dotnet ] && .dotnet/dotnet build-server shutdown >/dev/null 2>&1 || true
pkill -f "MSBuild.dll|VBCSCompiler|dotnet" 2>/dev/null || true
cd / && sync
umount /w 2>/dev/null || umount -l /w || true
if [ "$code" = 0 ]; then echo "runtime-build: done"; fi
exit "$code"
