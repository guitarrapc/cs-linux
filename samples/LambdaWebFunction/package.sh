#!/usr/bin/env bash
# Builds the Web Function's package: the NativeAOT binary, index.js, the image and its snapshot.
# Usage: samples/LambdaWebFunction/package.sh [IMAGE] [GUEST_PORT]   (needs dotnet, docker, zip)
#   (defaults httpd:2.4-alpine 80; RID=linux-arm64 by default, as Web Functions run on Graviton;
#    SNAPSHOT=0 leaves the snapshot out, so that every cold start boots)
# Writes out/<rid>/ and out/function-<rid>.zip, to upload to the function's code bucket.
set -euo pipefail
cd "$(dirname "$0")"
image=${1:-httpd:2.4-alpine}
port=${2:-80}
rid=${RID:-linux-arm64}
out=out/$rid
rm -rf "$out" && mkdir -p "$out"

# NativeAOT links against the build machine's glibc, and a binary linked on a new one does not
# start on Amazon Linux 2023 (glibc 2.34; Ubuntu 24.04's 2.39 gives fmod@GLIBC_2.38). So it is
# linked in a container with an old enough glibc. On x64 that is .NET's own cross-build image,
# against its Ubuntu 18.04 root (glibc 2.27), which also makes the arm64 binary. That image is
# x64 only, so an arm64 host links in Amazon Linux 2023 itself, with its GCC. CROSS=0 links on
# this host instead.
if [[ ${CROSS:-1} == 1 ]]; then
  repo=$(cd ../.. && pwd)
  dotnet_root=$(dirname "$(readlink -f "$(command -v dotnet)")")
  packages=$(dotnet nuget locals global-packages -l | sed 's/^global-packages: //; s:/$::')
  dotnet restore -r "$rid" >/dev/null
  run=(docker run --rm -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 -e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
    -e NUGET_PACKAGES="$packages" -v "$repo:$repo" -v "$dotnet_root:$dotnet_root:ro" -v "$packages:$packages" -w "$PWD")
  publish=("$dotnet_root/dotnet" publish --no-restore -c Release -r "$rid" -o "$out/publish")
  case $(uname -m)/$rid in
    x86_64/linux-arm64 | x86_64/linux-x64)
      [[ $rid == linux-arm64 ]] && cross=arm64 tag=arm64 || cross=x64 tag=amd64
      "${run[@]}" --user "$(id -u):$(id -g)" -e HOME=/tmp "mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-net11.0-cross-$tag" \
        "${publish[@]}" -p:SysRoot=/crossrootfs/$cross -p:LinkerFlavor=lld >/dev/null
      ;;
    aarch64/linux-arm64)
      # As root (dnf), then the files it made are given back to this user.
      "${run[@]}" -e HOME=/tmp amazonlinux:2023 sh -c 'dnf install -y -q gcc >/dev/null && "$@"; s=$?; chown -R '"$(id -u):$(id -g)"' "$0/obj" "$0/bin" "$0/out" ../../src/CsLinux.Core/obj ../../src/CsLinux.Core/bin; exit $s' \
        "$PWD" "${publish[@]}" -p:CppCompilerAndLinker=gcc >/dev/null
      ;;
    *) echo "RID $rid on $(uname -m): linux-arm64 or linux-x64 on x64, linux-arm64 on arm64" >&2; exit 2 ;;
  esac
else
  dotnet publish -c Release -r "$rid" -o "$out/publish" >/dev/null
fi
cp "$out/publish/main" index.js "$out/"
rm -rf "$out/publish"

# The image and the machine with its server running are made by a build for this host (the
# guest is arm64 on every host; the snapshot holds the guest's memory and devices, and a machine
# restores it only with the same kernel build).
args=()
[[ ${SNAPSHOT:-1} == 0 ]] && args+=(--no-snapshot)
dotnet run -c Release -- prepare "$image" "$out" --port "$port" "${args[@]}"

(cd "$out" && rm -f "../function-$rid.zip" && zip -q -9 "../function-$rid.zip" main index.js image.*)
du -h "$out"/* "out/function-$rid.zip"
echo "unzipped: $(du -sm "$out" | cut -f1) MiB (Web Functions: 512 MB at most)"
