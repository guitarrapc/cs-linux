#!/usr/bin/env bash
# Runs real software's own test suites in a Debian guest: CPython's standard library tests, Lua's
# test suite and zlib's, each built from source with gcc, a Node.js program whose V8 JIT rewrites
# its own machine code, and a new cargo project (crates.io dependencies) built and run. Packages come
# from deb.debian.org and the sources from github.com and crates.io, so the guest needs the network
# (and a proxy where the host has one).
#   scripts/compat-test.sh <path to cslinux> [cslinux options, e.g. --jit=block --cpus 2]
# CSLINUX_COMPAT_PROXY: an HTTP proxy for the guest (e.g. "$HTTPS_PROXY"); CSLINUX_COMPAT_CA: a CA
# bundle the guest's git must trust (for a proxy that intercepts TLS).
set -euo pipefail
bin="${1:?usage: compat-test.sh <cslinux> [options]}"
shift
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cp -r "$here/compat/guest.sh" "$here/compat/v8.js" "$here/compat/rust-app" "$work/"
if [ -n "${CSLINUX_COMPAT_CA:-}" ]; then cp "$CSLINUX_COMPAT_CA" "$work/ca.crt"; fi
net=(--allow '*')
if [ -n "${CSLINUX_COMPAT_PROXY:-}" ]; then net+=(--proxy "$CSLINUX_COMPAT_PROXY"); fi

set +e
"$bin" --distro debian -u root -m 3072 "${net[@]}" --timeout "${CSLINUX_COMPAT_TIMEOUT:-3000}" "$@" \
  --put "$work:/root" -c "sh /root/$(basename "$work")/guest.sh" 2>&1 | tee "$work/log"
code=${PIPESTATUS[0]}
set -e
[ "$code" = 0 ] || { echo "compat-test: the guest script exited with $code" >&2; exit 1; }
grep -q "^compat: all passed$" "$work/log" || { echo "compat-test: no pass line" >&2; exit 1; }
# The timed steps, for the job's summary on GitHub Actions.
if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
  { echo "| step | seconds |"; echo "|---|---|"; sed -n 's/^\(cargo [a-z -]*\): \([0-9.]*\) s$/| \1 | \2 |/p' "$work/log"; } >> "$GITHUB_STEP_SUMMARY"
fi
