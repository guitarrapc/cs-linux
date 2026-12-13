#!/usr/bin/env bash
# Downloads unkernel's Linux kernel module (WebAssembly), checks its digest, and translates it
# into C# with wasm2cs into src/CsLinux.Kernel/Generated, with the initramfs and command line
# the module carries in its custom sections. WASM2CS_OUTLINE=16000 outlines large blocks and loops
# (faster under the JIT, e.g. `dotnet run`; slower in the published ReadyToRun build).
set -euo pipefail

UNKERNEL_REPO=${UNKERNEL_REPO:-pithings/unkernel}
UNKERNEL_RELEASE=${UNKERNEL_RELEASE:-v0.3.0-261207-8a09fc1}
UNKERNEL_ASSET=${UNKERNEL_ASSET:-unkernel-up.wasm}
UNKERNEL_SHA256=${UNKERNEL_SHA256:-74d63419e054458a1a7934b220f74afa78958db161644be58e8f6fed4da418e9}
# The guest's end of host programs: go-linux's internal/hostprog/guest (MIT), an arm64 Linux
# executable, taken as go-linux builds it at this commit.
GOLINUX_COMMIT=${GOLINUX_COMMIT:-5ae4ccdb24b1d1ff96269b256285de4a2c44ad03}
HOSTPROG_SHA256=${HOSTPROG_SHA256:-690f376bef542f3be633860929edf1605105d16095ff248418dba02da83d26e2}

root=$(cd "$(dirname "$0")/.." && pwd)
cache="$root/.cache"
wasm="$cache/$UNKERNEL_RELEASE/$UNKERNEL_ASSET"
out="$root/src/CsLinux.Kernel/Generated"

if [ ! -f "$wasm" ]; then
	mkdir -p "$(dirname "$wasm")"
	curl -fSL --proto '=https' --tlsv1.2 -o "$wasm.download" \
		"https://github.com/$UNKERNEL_REPO/releases/download/$UNKERNEL_RELEASE/$UNKERNEL_ASSET"
	mv "$wasm.download" "$wasm"
fi
digest() { (command -v sha256sum >/dev/null && sha256sum "$1" || shasum -a 256 "$1") | cut -d' ' -f1; }
sum=$(digest "$wasm")
if [ "$sum" != "$UNKERNEL_SHA256" ]; then
	echo "gen-kernel: $wasm has digest $sum, expected $UNKERNEL_SHA256" >&2
	exit 1
fi
hostprog="$cache/go-linux-$GOLINUX_COMMIT/hostprog.linux-arm64"
if [ ! -f "$hostprog" ]; then
	mkdir -p "$(dirname "$hostprog")"
	curl -fSL --proto '=https' --tlsv1.2 -o "$hostprog.download" \
		"https://raw.githubusercontent.com/goccy/go-linux/$GOLINUX_COMMIT/internal/hostprog/guest.linux-arm64"
	mv "$hostprog.download" "$hostprog"
fi
sum=$(digest "$hostprog")
if [ "$sum" != "$HOSTPROG_SHA256" ]; then
	echo "gen-kernel: $hostprog has digest $sum, expected $HOSTPROG_SHA256" >&2
	exit 1
fi

wasm2cs="$root/external/wasm2cs"
if [ ! -f "$wasm2cs/src/Wasm2Cs.Cli/Wasm2Cs.Cli.csproj" ]; then
	echo "gen-kernel: wasm2cs is missing: run git submodule update --init" >&2
	exit 1
fi
dotnet build "$wasm2cs/src/Wasm2Cs.Cli" -c Release -v quiet -nologo >/dev/null
rm -rf "$out"
mkdir -p "$out"
dotnet "$wasm2cs/src/Wasm2Cs.Cli/bin/Release/net11.0/Wasm2Cs.Cli.dll" \
	-i "$wasm" -o "$out" \
	-n CsLinux.Kernel -c Kernel \
	--no-bounds-checks --data resource \
	--outline "${WASM2CS_OUTLINE:-0}" \
	--table-calls kw_run,kw_set_pgd,kw_flush_tlb_all,kw_flush_tlb_range \
	--custom-section unkernel.initrd="$out/initrd.cpio" \
	--custom-section unkernel.cmdline="$out/cmdline"
echo "$UNKERNEL_SHA256" > "$out/kernel.sha256"
cp "$hostprog" "$out/hostprog"
