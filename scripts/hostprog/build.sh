#!/usr/bin/env bash
# Builds src/CsLinux.Core/Resources/hostprog.linux-arm64, the guest's end of host programs and
# images: go-linux's internal/hostprog/guest at COMMIT with first.patch, which adds the program
# that is process 1 of an image's root (GuestCommand.AsInit). Needs git and Go.
#   scripts/hostprog/build.sh [--check]     --check: compare with the committed file instead
set -euo pipefail
# The Go that built go-linux's own copy (go version guest.linux-arm64): with it, and without the
# patch, this gives that file bit for bit.
GO=go1.26.2
COMMIT=4ea7def10637184fe11efff1a32cf3323cd8a304
here=$(cd "$(dirname "$0")" && pwd)
out=$here/../../src/CsLinux.Core/Resources/hostprog.linux-arm64
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
git clone -q --filter=blob:none --no-checkout https://github.com/goccy/go-linux "$tmp/src"
git -C "$tmp/src" -c advice.detachedHead=false checkout -q "$COMMIT"
git -C "$tmp/src" apply "$here/first.patch"
(cd "$tmp/src" && GOTOOLCHAIN=$GO GOWORK=off GOOS=linux GOARCH=arm64 CGO_ENABLED=0 go build -trimpath \
	-ldflags='-s -w -buildid=' -o "$tmp/guest" ./internal/hostprog/guest)
if [ "${1:-}" = --check ]; then
	cmp "$tmp/guest" "$out" && echo "the committed file is this build"
else
	install -m 644 "$tmp/guest" "$out"
	sha256sum "$out"
fi
