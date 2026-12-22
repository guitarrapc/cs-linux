#!/usr/bin/env bash
# Builds launcher.c into ../Resources/launcher.linux-{x64,arm64} (needs clang and lld).
set -euo pipefail
cd "$(dirname "$0")"
for t in x86_64:x64 aarch64:arm64; do
  clang --target="${t%%:*}-linux-gnu" -Os -Wall -Wextra -ffreestanding -fno-stack-protector -fno-builtin \
    -fno-asynchronous-unwind-tables -fno-unwind-tables -static -nostdlib -fuse-ld=lld -fno-pic \
    -Wl,--build-id=none,-z,noexecstack,-z,max-page-size=65536,-s -Wno-unused-command-line-argument \
    -o "../Resources/launcher.linux-${t##*:}" launcher.c
done
