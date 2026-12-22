#!/bin/sh
# The guest side of scripts/compat-test.sh (Debian, as root). Prints "compat: all passed" at the end.
set -eu
dir=$(dirname "$0")
[ -f "$dir/ca.crt" ] && export GIT_SSL_CAINFO="$dir/ca.crt" CARGO_HTTP_CAINFO="$dir/ca.crt"
step() { echo "compat: $*"; }
fail() { echo "compat: FAILED: $*"; exit 1; }

step "apt-get install"
apt-get update > /tmp/apt.log 2>&1 || { tail -30 /tmp/apt.log; fail "apt-get update"; }
apt-get install -y --no-install-recommends python3 libpython3.13-testsuite gcc libc6-dev make git nodejs rustc cargo > /tmp/apt.log 2>&1 \
  || { tail -30 /tmp/apt.log; fail "apt-get install"; }

# CPython: modules whose tests pass on Linux and in the guest (test_socket's UDPLITE tests don't:
# the kernel has no UDP-Lite).
step "python3 -m test"
cd /tmp
python3 -m test -j2 -W --timeout 600 \
  test_math test_json test_re test_bisect test_heapq test_struct test_float test_int test_long test_decimal \
  test_fractions test_statistics test_string test_bytes test_list test_dict test_set test_itertools \
  test_functools test_collections test_datetime test_hashlib test_zlib test_binascii test_base64 test_csv \
  test_pickle test_array test_random test_sort test_operator test_textwrap test_difflib test_os \
  test_subprocess test_threading test_mmap test_signal test_select test_tempfile test_shutil test_fcntl \
  test_time >/tmp/py.log 2>&1 || { grep -A12 -E "^(FAIL|ERROR): " /tmp/py.log; tail -40 /tmp/py.log; fail "python3 -m test"; }
tail -6 /tmp/py.log

step "zlib: build, make test"
cd /tmp && git -c advice.detachedHead=false clone -q --depth 1 --branch v1.3.1 https://github.com/madler/zlib || fail "git clone zlib"
cd zlib && ./configure >/dev/null && make -j2 >/dev/null 2>&1 || fail "zlib build"
make test >/tmp/zlib.log 2>&1 || { cat /tmp/zlib.log; fail "zlib make test"; }
grep "zlib test OK" /tmp/zlib.log

step "lua: build, testes/all.lua"
cd /tmp && git -c advice.detachedHead=false clone -q --depth 1 --branch v5.5.0 https://github.com/lua/lua || fail "git clone lua"
cd lua && { make -j2 >/tmp/lua-build.log 2>&1 || { tail -20 /tmp/lua-build.log; fail "lua build"; }; }
cd testes && ../lua -e "_U=true" all.lua >/tmp/lua.log 2>&1 || { tail -30 /tmp/lua.log; fail "lua testes"; }
grep "final OK" /tmp/lua.log || { tail -30 /tmp/lua.log; fail "lua testes"; }

# Node.js: V8 writes machine code and rewrites it as it tiers up and deopts.
step "node: V8's JIT"
want="752938 4470.675377 2943846757 2630742425 2000000000000.5 3189019177 193015 130 613 176480 b7aee2960a26f6ab 100000"
for i in 1 2; do
  got=$(node "$dir/v8.js") || fail "node exited with $?"
  [ "$got" = "$want" ] || fail "node printed: $got"
done
echo "$got"

# Rust: a new cargo project with dependencies from crates.io, built and run (each step timed).
step "rust: cargo new, build, run"
now() { date +%s.%N; }
since() { awk -v a="$1" -v b="$(now)" 'BEGIN { printf "%.1f", b - a }'; }
export CARGO_TERM_COLOR=never
cd /tmp && t=$(now) && cargo new -q app || fail "cargo new"
echo "cargo new: $(since "$t") s"
cd app && cp "$dir/rust-app/main.rs" src/ && cargo add -q regex@1 serde_json@1 sha2@0.10 || fail "cargo add"
t=$(now); cargo build --release -q || fail "cargo build"
echo "cargo build --release: $(since "$t") s"
want="193015 1000 b7113da4d5a35d961863ea4bd3ed3a6dfc8b53f52d4ffdbeb315e0a26189b618 863731"
t=$(now); got=$(cargo run --release -q) || fail "cargo run"
echo "cargo run --release: $(since "$t") s"
[ "$got" = "$want" ] || fail "the program printed: $got"
echo "$got"

echo "compat: all passed"
