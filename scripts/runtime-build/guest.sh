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
# The root is an overlay kept in memory: NuGet's package folder (several GB) and temporary files
# go on the disk.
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

step "build.sh -subset $subsets $*"
t=$(now)
set +e
./build.sh -subset "$subsets" "$@" > /w/build.log 2>&1
code=$?
set -e
echo "build.sh: $(( $(now) - t )) s, exit $code"
if [ "$code" != 0 ]; then
  # The first errors with what led to them (NuGet's retries name the URL), without stack frames.
  grep -n -E "error|Retrying|NU1[0-9]{3}|NU3[0-9]{3}|Failed to build|Build FAILED" /w/build.log | grep -v -E "^[0-9]+: +at " | head -60 || true
  first=$(grep -n -m1 -E "error" /w/build.log | cut -d: -f1)
  [ -n "$first" ] && sed -n "$(( first > 20 ? first - 20 : 1 )),$(( first + 10 ))p" /w/build.log
fi
tail -15 /w/build.log
find artifacts/bin -maxdepth 3 -type d | head -20
# MSBuild's and the compiler servers' processes keep files open on the disk.
[ -x .dotnet/dotnet ] && .dotnet/dotnet build-server shutdown >/dev/null 2>&1 || true
pkill -f "MSBuild.dll|VBCSCompiler|dotnet" 2>/dev/null || true
cd / && sync
umount /w 2>/dev/null || umount -l /w || true
if [ "$code" = 0 ]; then echo "runtime-build: done"; fi
exit "$code"
