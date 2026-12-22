#!/bin/bash
# direct-proto: one group of guest programs with the JIT and with CSLINUX_DIRECT=1, same runner.
# Usage: run.sh <cslinux> sh|sdk|node|tune|attack|perf
set -u
cs=$1; what=$2
one() { # label, image, script, env...
  local label=$1 image=$2 script=$3; shift 3
  echo "== $label"
  local s=$(date +%s.%N)
  timeout 400 env "$@" "$cs" --image "$image" -m 4096 -c "$script" 2>&1 | tail -n 40
  echo "-- status ${PIPESTATUS[0]}, $(awk "BEGIN { printf \"%.1f\", $(date +%s.%N) - $s }") s in all"
}
T='up() { awk "{ print int(\$1 * 1000) }" /proc/uptime; }; t() { n=$1; shift; s=$(up); "$@" >/tmp/o 2>&1 || { echo FAIL $n; tail -n 15 /tmp/o; }; e=$(up); echo "$n $((e - s)) ms"; }; '
case $what in
sh) image=alpine:3.22
  script=$T'uname -a; t sha sh -c "head -c 268435456 /dev/zero | sha256sum | grep -q ^a6d72ac7690f53be6ae46ba88506bd97302a093f7108472bd9efc3cefda06484"
t loop sh -c "i=0; while [ \$i -lt 1000000 ]; do i=\$((i+1)); done"
t fork sh -c "i=0; while [ \$i -lt 500 ]; do /bin/true; i=\$((i+1)); done"
t gzip sh -c "head -c 67108864 /dev/urandom | gzip | gunzip | wc -c | grep -q 67108864"
t find sh -c "find / -xdev | sort | md5sum"' ;;
attack) image=alpine:3.22; script= ;;
perf) image=alpine:3.22
  script=$T't fork sh -c "i=0; while [ \$i -lt 6000 ]; do /bin/true; i=\$((i+1)); done"' ;;
tune) image=alpine:3.22
  script=$T't fork sh -c "i=0; while [ \$i -lt 1000 ]; do /bin/true; i=\$((i+1)); done"
t pipe sh -c "head -c 134217728 /dev/zero | cat | wc -c"' ;;
node) image=node:24-slim
  script=$T't start node -e 0; t start2 node -e 0
t loop node -e "let s=0;for(let i=0;i<3e8;i++)s=(s+i*7)|0;if(s===1)process.exit(1)"
t json node -e "const a=[];for(let i=0;i<1e5;i++)a.push({i,s:String(i)});for(let k=0;k<20;k++)JSON.parse(JSON.stringify(a))"' ;;
sdk) image=mcr.microsoft.com/dotnet/sdk:11.0
  script='export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 MSBUILDDISABLENODEREUSE=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false; cd /tmp; '$T't new dotnet new console -o a; cd a; t build dotnet build --disable-build-servers; t run dotnet bin/Debug/net11.0/a.dll; cat /tmp/o' ;;
esac
if [ "$what" = attack ]; then
  CSLINUX_DIRECT=1 CSLINUX_DIRECT_TRACE=1 timeout 300 "$cs" --image "$image" -m 1024 -v "$(dirname "$0"):/a:ro" -c '/a/attack; uname -s; ls / | wc -l' 2>&1 | tail -n 60
  exit
fi
if [ "$what" = perf ]; then
  # Where the host's time goes while the guest starts processes.
  sudo apt-get install -y -q linux-tools-common "linux-tools-$(uname -r)" >/dev/null 2>&1
  sudo sysctl -q kernel.perf_event_paranoid=-1 kernel.kptr_restrict=0
  one "direct" "$image" "echo" CSLINUX_DIRECT=1 >/dev/null
  one "direct" "$image" "$script" CSLINUX_DIRECT=1 CSLINUX_DIRECT_TRACE=1 &
  sleep 2; sudo perf record -q -a -g -F 1999 -o /tmp/p.data -- sleep 3; wait
  sudo chmod a+r /tmp/p.data
  echo "== threads"; perf report -i /tmp/p.data --no-children -g none -s comm,pid 2>/dev/null | grep -v '^#' | grep . | head -12
  echo "== symbols"; perf report -i /tmp/p.data --no-children -g none -s comm,sym 2>/dev/null | grep -v '^#' | grep . | head -70
  echo "== inclusive"; perf report -i /tmp/p.data --children -g none -s comm,sym 2>/dev/null | grep -v '^#' | grep . | head -90
  exit
fi
if [ "$what" = tune ]; then
  echo "== native (docker)"; docker run --rm "$image" sh -c "$script" 2>/dev/null
  one "JIT" "$image" "$script" A=1
  for e in A=1 A=1; do
    one "direct $e" "$image" "$script" CSLINUX_DIRECT=1 CSLINUX_DIRECT_TRACE=1 $e
  done
  exit
fi
echo "== native (docker)"
docker pull -q "$image" >/dev/null; for i in 1 2; do docker run --rm --cpus 4 "$image" sh -c "$script" 2>&1 | tail -n 20; done
for i in 1 2 3; do
  one "JIT $i" "$image" "$script" A=1
  one "direct $i" "$image" "$script" CSLINUX_DIRECT=1 CSLINUX_DIRECT_TRACE=1
done
