#!/usr/bin/env bash
# Rebuilds src/CsLinux.Core/Viewer/Assets/unkernel.js: unkernel's VA-API host (js/core/va.ts and
# the codec modules it imports) and virtio-gpu 3D renderer (js/core/gl-gpu.ts and what it
# imports), MIT, at the unkernel release the kernel comes from, bundled for the viewer page with
# esbuild. The bundle is committed; this script shows where it comes from.
set -euo pipefail
release=v0.3.0-261207-8a09fc1
esbuild_version=0.25.12
root=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/src"
for f in va va-codec va-vp9 va-h264 va-av1 va-hevc va-enc gl-gpu virtio-gpu display simd; do
  curl -fsSL -o "$work/src/$f.ts" "https://raw.githubusercontent.com/pithings/unkernel/$release/js/core/$f.ts"
done
printf 'export { VaHost, VA_PORT } from "./va.ts";\nexport { GpuRenderer } from "./gl-gpu.ts";\n' > "$work/src/entry.ts"
cd "$work"
npm init -y >/dev/null
npm i --silent "esbuild@$esbuild_version"
./node_modules/.bin/esbuild src/entry.ts --bundle --format=esm --target=es2022 \
  --banner:js="// unkernel $release js/core/va*.ts, gl-gpu.ts (MIT, Copyright (C) 2026 Pooya Parsa), bundled by scripts/build-viewer-js.sh" \
  --outfile="$root/src/CsLinux.Core/Viewer/Assets/unkernel.js"
