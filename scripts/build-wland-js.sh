#!/usr/bin/env bash
# Rebuilds src/CsLinux.Core/Viewer/Assets/wland.js and wland.wasm: wland's browser compositor
# (https://github.com/pithings/wland; npm package `wland`), at the version whose relay (wlandr)
# the Debian image of the pinned unkernel release carries (guest/distro/debian/pins.sh), so the
# two speak one protocol. wland.js is the package's client and stream link bundled with esbuild
# (MIT); wland.wasm is the compositor core as published (MPL-2.0, unmodified). Both are
# committed; this script shows where they come from.
set -euo pipefail
version=0.1.0-261208-e72f4c9
integrity=sha512-39fQYg5H8MpqIjk5wNiKUWgLmUt7lDdP6awqsVP3YmWY7tATM5pJkilF0efVVWQyQfmyuisKUgXj7+eVpdcvzw==
esbuild_version=0.25.12
root=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cd "$work"
npm init -y >/dev/null
npm i --silent --ignore-scripts "wland@$version" "esbuild@$esbuild_version"
got=$(node -p "require('./package-lock.json').packages['node_modules/wland'].integrity")
[ "$got" = "$integrity" ] || { echo "wland $version: integrity $got, expected $integrity" >&2; exit 1; }
cat > entry.mjs <<'JS'
export { createWland } from "wland/client";
export { createStreamLink } from "./node_modules/wland/dist/link-stream.mjs";
export { layoutKeymap } from "wland/keymaps";
JS
./node_modules/.bin/esbuild entry.mjs --bundle --format=esm --target=es2022 \
  --banner:js="// wland $version dist/client.mjs, link-stream.mjs, keymaps.mjs (MIT, Copyright (c) 2026 Pooya Parsa), bundled by scripts/build-wland-js.sh" \
  --outfile="$root/src/CsLinux.Core/Viewer/Assets/wland.js"
cp node_modules/wland/dist/wland.wasm "$root/src/CsLinux.Core/Viewer/Assets/wland.wasm"
cp node_modules/wland/LICENSE "$root/licenses/wland/LICENSE"
