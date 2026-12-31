#!/usr/bin/env bash
# Builds src/CsLinux.Core/HostEdits/repeat.elf from repeat.c, with clang and lld or (CC=) an arm64 Linux gcc.
set -euo pipefail
cd "$(dirname "$0")/../src/CsLinux.Core/HostEdits"
cc=${CC:-clang --target=aarch64-linux-gnu -fuse-ld=lld}
$cc -Os -Wall -static -nostdlib -ffreestanding -fno-pic -fno-stack-protector \
  -mgeneral-regs-only -mno-outline-atomics -fno-asynchronous-unwind-tables -mbranch-protection=none \
  -Wl,--build-id=none,-z,noexecstack,-z,max-page-size=4096 -s -o repeat.elf repeat.c
