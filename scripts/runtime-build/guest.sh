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

step "apt-get install"
t=$(now)
apt-get update >/dev/null 2>&1
apt-get install -y --no-install-recommends cmake llvm lld clang build-essential python-is-python3 curl git \
  libicu-dev liblttng-ust-dev libssl-dev libkrb5-dev ninja-build cpio zlib1g-dev ca-certificates >/dev/null 2>&1
echo "apt-get install: $(( $(now) - t )) s"

mkdir -p /w && mount /dev/wdb /w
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

step "build.sh -subset $subsets $*"
t=$(now)
set +e
./build.sh -subset "$subsets" "$@" > /w/build.log 2>&1
code=$?
set -e
echo "build.sh: $(( $(now) - t )) s, exit $code"
grep -E "error|Build FAILED|Failed to build" /w/build.log | head -20 || true
tail -15 /w/build.log
find artifacts/bin -maxdepth 3 -type d | head -20
cd / && sync && umount /w
[ "$code" = 0 ] && echo "runtime-build: done"
exit "$code"
