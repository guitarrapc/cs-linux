#!/usr/bin/env bash
# Builds src/CsLinux.Core/Jit/Direct/stub.elf from stub.c (any host with an arm64 Linux gcc).
set -euo pipefail
cd "$(dirname "$0")/../src/CsLinux.Core/Jit/Direct"
cc=${CC:-aarch64-linux-gnu-gcc}
"$cc" -O2 -Wall -static -nostdlib -ffreestanding -fno-pic -no-pie -fno-stack-protector -fno-tree-loop-distribute-patterns \
  -mgeneral-regs-only -mno-outline-atomics -fno-asynchronous-unwind-tables -mbranch-protection=none \
  -Wl,-Ttext-segment=0x5a5a00000000,--build-id=none,-z,noexecstack,-z,max-page-size=65536 -s -o stub.elf stub.c
