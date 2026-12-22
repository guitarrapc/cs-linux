#!/usr/bin/env bash
# Boots cs-linux (the cslinux command) a few times and checks commands run through the guest's session service.
#   scripts/smoke-test.sh <path to cslinux>
set -euo pipefail
bin="${1:?usage: smoke-test.sh <cslinux>}"
fail() { echo "smoke-test: $*" >&2; exit 1; }
# timeout(1) is GNU coreutils': macOS has none, so perl's alarm (kept across exec) stands in.
with_timeout() { if command -v timeout >/dev/null; then timeout "$@"; else perl -e 'alarm shift; exec @ARGV or die' "$@"; fi; }

# Git Bash on Windows: give cslinux Windows paths (C:/...), pass guest paths (/tmp) unconverted,
# and make real symbolic links (which need Developer Mode).
if command -v cygpath >/dev/null 2>&1; then
  export MSYS_NO_PATHCONV=1 MSYS=winsymlinks:nativestrict
  mktemp() { cygpath -m "$(command mktemp "$@")"; }
fi

out=$("$bin" --timeout 120 -c 'uname -m')
[ "$out" = aarch64 ] || fail "uname -m: got '$out'"

set +e
out=$("$bin" --timeout 120 -c 'echo out; echo err >&2; exit 3' 2>/tmp/smoke-stderr.$$)
code=$?
set -e
err=$(cat /tmp/smoke-stderr.$$); rm -f /tmp/smoke-stderr.$$
[ "$code" = 3 ] || fail "exit code: got $code"
[ "$out" = out ] || fail "stdout: got '$out'"
[ "$err" = err ] || fail "stderr: got '$err'"

out=$(head -c 1000000 /dev/zero | "$bin" --timeout 120 -- sha256sum)
[ "${out%% *}" = d29751f2649b32ff572b5e0a9f541ea660a50f94ff0beedfb0b692b924cc8025 ] || fail "stdin sha256: got '$out'"

out=$("$bin" --timeout 120 -e FOO=bar -w /tmp -c 'echo $FOO $(pwd)')
[ "$out" = "bar /tmp" ] || fail "env and workdir: got '$out'"

set +e
"$bin" --timeout 5 -c 'sleep 100' 2>/dev/null
code=$?
set -e
[ "$code" = 124 ] || fail "timeout: got exit code $code"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/in/sub" "$tmp/out"
echo hello > "$tmp/in/sub/a.txt"
out=$("$bin" --timeout 120 --put "$tmp/in:/work" -c 'cat /work/in/sub/a.txt; echo made > /work/in/new.txt' --get "/work/in:$tmp/out")
[ "$out" = hello ] || fail "put: got '$out'"
[ "$(cat "$tmp/out/in/new.txt")" = made ] || fail "get: new.txt missing"
[ "$(cat "$tmp/out/in/sub/a.txt")" = hello ] || fail "get: a.txt missing"

# A machine saved to a file goes on in another cslinux process, its background process still running.
"$bin" --timeout 120 --save-snapshot "$tmp/m.snap" -c 'echo saved > /tmp/note; (while :; do echo x >> /tmp/ticks; sleep 0.2; done) >/dev/null 2>&1 &'
[ -s "$tmp/m.snap" ] || fail "--save-snapshot: no file"
for i in 1 2; do
  out=$("$bin" --timeout 120 --restore "$tmp/m.snap" -c 'cat /tmp/note; a=$(wc -l < /tmp/ticks); sleep 1; b=$(wc -l < /tmp/ticks); [ "$b" -gt "$a" ] && echo ticking')
  [ "$out" = "$(printf 'saved\nticking')" ] || fail "--restore ($i): got '$out'"
done
if "$bin" --timeout 120 --restore "$tmp/m.snap" --allow '*' -c true 2>/dev/null; then fail "--restore: a network for a snapshot saved without one"; fi

out=$(echo 'stty size' | TERM=xterm "$bin" --timeout 120 -t -- sh | tr -d '\r' | grep -E '^[0-9]+ [0-9]+$' || true)
[ "$out" = "24 80" ] || fail "tty: got '$out'"

# Host directories (-v): reads, writes, mkdir/rm/mv, a read-only mount, and links out of the
# directory that must not lead out of it.
mkdir -p "$tmp/vol/keep" "$tmp/vol/gone" "$tmp/ro" "$tmp/outside"
echo from-host > "$tmp/vol/host.txt"
echo old > "$tmp/vol/old.txt"
echo ro-file > "$tmp/ro/f.txt"
echo host-secret > "$tmp/outside/secret.txt"
ln -s "$tmp/outside" "$tmp/vol/abs-link"
ln -s ../outside/secret.txt "$tmp/vol/rel-link"
ln -s "$tmp/vol" "$tmp/vol-link"
out=$("$bin" --timeout 120 -v "$tmp/vol-link:/mnt/vol" -v "$tmp/ro:/mnt/ro:ro" -c '
cat /mnt/vol/host.txt
echo from-guest > /mnt/vol/guest.txt
mkdir /mnt/vol/made && echo x > /mnt/vol/made/x.txt
rm /mnt/vol/host.txt && rmdir /mnt/vol/gone
mv /mnt/vol/old.txt /mnt/vol/keep/new.txt
cat /mnt/ro/f.txt')
[ "$out" = "$(printf 'from-host\nro-file')" ] || fail "volume: got '$out'"
[ "$(cat "$tmp/vol/guest.txt")" = from-guest ] || fail "volume: guest.txt missing on the host"
[ "$(cat "$tmp/vol/made/x.txt")" = x ] || fail "volume: mkdir"
[ ! -e "$tmp/vol/host.txt" ] && [ ! -e "$tmp/vol/gone" ] || fail "volume: rm"
[ ! -e "$tmp/vol/old.txt" ] && [ "$(cat "$tmp/vol/keep/new.txt")" = old ] || fail "volume: mv"
for cmd in 'echo no > /mnt/ro/g.txt' 'rm /mnt/ro/f.txt' 'mkdir /mnt/ro/d' 'echo no >> /mnt/ro/f.txt'; do
  if "$bin" --timeout 120 -v "$tmp/ro:/mnt/ro:ro" -c "$cmd" 2>/dev/null; then fail "read-only volume: '$cmd' succeeded"; fi
done
[ "$(ls "$tmp/ro")" = f.txt ] && [ "$(cat "$tmp/ro/f.txt")" = ro-file ] || fail "read-only volume: changed"
set +e
out=$("$bin" --timeout 120 -v "$tmp/vol:/mnt/vol" -c 'cat /mnt/vol/abs-link/secret.txt; cat /mnt/vol/rel-link; ls /mnt/vol/abs-link/; readlink /mnt/vol/rel-link' 2>&1)
set -e
case "$out" in *host-secret*) fail "volume: a link led out of the directory: '$out'" ;; esac
if printf '%s\n' "$out" | grep -qx secret.txt; then fail "volume: a link listed a directory outside: '$out'"; fi
case "$out" in *../outside/secret.txt*) ;; *) fail "volume: readlink: got '$out'" ;; esac

# Published port (-p): a host connection reaches a listener in the guest, both ways.
port=$((20000 + RANDOM % 20000))
"$bin" --timeout 120 -p "$port:8080" -c 'nc -l -p 8080 -e sh -c "echo published; read x; echo got:\$x"' > "$tmp/publish.txt" 2>&1 &
pub=$!
out=
for _ in $(seq 1 100); do
  if { exec 3<>"/dev/tcp/127.0.0.1/$port"; } 2>/dev/null; then
    echo hello >&3
    out=$(with_timeout 30 cat <&3 || true)
    exec 3>&-
    case "$out" in *got:hello*) break ;; esac
  fi
  sleep 0.5
done
wait "$pub" || fail "publish: guest exited with $?: $(cat "$tmp/publish.txt")"
[ "$out" = "$(printf 'published\ngot:hello')" ] || fail "publish: got '$out'"

# Network (--allow): DHCP, a TCP download from a host server, UDP, DNS and the rules. The guest
# reaches the host on its own non-loopback address, a private one: --allow-private-ip.
# hostname -I is Linux's; macOS has none (and under pipefail its failure would end the script
# here without a word), so ipconfig names the address of the default route's interface there.
# Windows' hostname and ipconfig take other arguments and print other things: whatever is not an
# IPv4 address leaves hostip empty, and the check skipped.
hostip=$({ hostname -I 2>/dev/null ||
  { [ "$(uname -s)" = Darwin ] && ipconfig getifaddr "$(route -n get default 2>/dev/null | awk '/interface:/{print $2}')" 2>/dev/null; } ||
  true; } | awk '{print $1}' | grep -E '^[0-9]+(\.[0-9]+){3}$' || true)
if [ -n "$hostip" ] && command -v python3 >/dev/null; then
  mkdir -p "$tmp/www"
  head -c 2000000 /dev/urandom > "$tmp/www/blob"
  want=$( (sha256sum "$tmp/www/blob" 2>/dev/null || shasum -a 256 "$tmp/www/blob") | cut -d' ' -f1)
  httpport=$((20000 + RANDOM % 20000)); udpport=$((httpport + 1))
  (cd "$tmp/www" && exec python3 -m http.server "$httpport" --bind "$hostip") >/dev/null 2>&1 &
  httpd=$!
  python3 -c '
import socket, sys
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.bind((sys.argv[1], int(sys.argv[2])))
while True:
    d, a = s.recvfrom(2048)
    s.sendto(b"echo:" + d, a)' "$hostip" "$udpport" >/dev/null 2>&1 &
  udpd=$!
  # The HTTP server can take longer than a second to listen (macOS's Intel runners did).
  for _ in $(seq 1 50); do
    if { exec 4<>"/dev/tcp/$hostip/$httpport"; } 2>/dev/null; then exec 4>&-; break; fi
    sleep 0.2
  done
  sleep 1
  out=$("$bin" --timeout 120 --allow "$hostip" --allow-private-ip -c "
ip -4 addr show eth0 | grep -o 'inet [0-9./]*'
wget -q -O- http://$hostip:$httpport/blob | sha256sum | cut -d' ' -f1
echo ping | nc -u -w 3 $hostip $udpport
nslookup denied.example 10.0.2.3 >/dev/null 2>&1 || echo nxdomain
wget -q -T 5 -O /dev/null http://192.0.2.1/ 2>/dev/null || echo refused" 2>&1)
  kill "$httpd" "$udpd" 2>/dev/null || true
  [ "$out" = "$(printf 'inet 10.0.2.15/24\n%s\necho:ping\nnxdomain\nrefused' "$want")" ] || fail "network: got '$out'"
else
  echo "smoke-test: network check skipped (no host address or python3)"
fi

# A bundle: this binary and an image as one executable (cslinux bundle). The image is made in the
# guest, so that its modes and links are the same from every host. Only a native binary (NativeAOT)
# can be a bundle: the .NET runtime's says so.
exe=; case "$bin" in *.exe) exe=.exe ;; esac
"$bin" --timeout 120 --get "/tmp/image.tar:$tmp" -c '
mkdir -p /i/r/bin /i/r/tmp && cd /i && cp /bin/busybox r/bin/ && for a in sh cat echo wc env nc true; do ln -s busybox r/bin/$a; done
tar -C r -cf layer.tar . && d=$(sha256sum layer.tar | cut -d" " -f1)
printf "{\"architecture\":\"arm64\",\"os\":\"linux\",\"config\":{\"Env\":[\"PATH=/bin\"],\"Cmd\":[\"echo\",\"the image\"]},\"rootfs\":{\"type\":\"layers\",\"diff_ids\":[\"sha256:$d\"]}}" > config.json
printf "[{\"Config\":\"config.json\",\"RepoTags\":[\"smoke:1\"],\"Layers\":[\"layer.tar\"]}]" > manifest.json
tar -cf /tmp/image.tar manifest.json config.json layer.tar'
export CSLINUX_IMAGE_CACHE="$tmp/images"
app="$tmp/app$exe"
if err=$("$bin" bundle -e BAKED=1 -e FROM_HOST "$tmp/image.tar" -v ./shared:/shared -v data:/data -o "$app" 2>&1); then
  out=$("$bin" bundle "$tmp/image.tar" -o "$tmp/plain$exe")
  case "$out" in *"boot template"*) ;; *) fail "bundle: no boot template: '$out'" ;; esac
  # What the bundle needs is in it: it runs without the image and the caches.
  rm -rf "$CSLINUX_IMAGE_CACHE"
  check_plain() {
    [ "$("$tmp/plain$exe")" = "the image" ] || fail "bundle ($1): the image's own command"
    [ "$("$tmp/plain$exe" echo an 'argument  or' two)" = "an argument  or two" ] || fail "bundle ($1): arguments"
    [ "$(head -c 100000 /dev/zero | "$tmp/plain$exe" wc -c)" = 100000 ] || fail "bundle ($1): stdin"
    set +e; "$tmp/plain$exe" sh -c 'exit 7'; code=$?; set -e
    [ "$code" = 7 ] || fail "bundle ($1): exit code $code"
    "$tmp/plain$exe" --cslinux --verify >/dev/null || fail "bundle ($1): --verify"
  }
  check_plain made
  trace=$(CSLINUX_CACHE="$tmp/empty-cache" "$tmp/plain$exe")
  [ "$trace" = "the image" ] && [ ! -e "$tmp/empty-cache/templates" ] || fail "bundle: it made a template where it carries one"
  mkdir -p "$tmp/run/shared"
  if (cd "$tmp/run" && "$app" true </dev/null 2>/dev/null); then fail "bundle: it took a host directory unasked"; fi
  echo from-host > "$tmp/run/shared/f"
  for i in 1 2; do
    out=$(cd "$tmp/run" && CSLINUX_CACHE="$tmp/cache" FROM_HOST=yes "$app" --cslinux --allow-access -- sh -c 'cat /shared/f; echo "$BAKED $FROM_HOST"; echo x >> /data/n; wc -l < /data/n')
    [ "$out" = "$(printf 'from-host\n1 yes\n%s' "$i")" ] || fail "bundle: volumes and variables ($i): got '$out'"
  done
  out=$(cd "$tmp/run" && CSLINUX_CACHE="$tmp/cache" "$app" --cslinux --allow-access -e BAKED=2 -m 300 -- sh -c 'echo "$BAKED"; echo --cslinux')
  [ "$out" = "$(printf '2\n--cslinux')" ] || fail "bundle: --cslinux options: got '$out'"
  out=$("$tmp/plain$exe" --cslinux --licenses)
  case "$out" in *"GNU GENERAL PUBLIC LICENSE"*) ;; *) fail "bundle: --licenses" ;; esac
  if [ "$(uname -s)" = Darwin ] && codesign -d "$bin" 2>/dev/null; then
    codesign --verify --strict --verbose=4 "$tmp/plain" || fail "bundle: its signature"
    want=$(codesign -d --entitlements - --xml "$bin" 2>/dev/null || true)
    [ "$(codesign -d --entitlements - --xml "$tmp/plain" 2>/dev/null || true)" = "$want" ] || fail "bundle: its entitlements"
  fi
  if [ "$(uname -s)" = Darwin ]; then
    # Signed by codesign afterwards, as with a certificate.
    codesign --force --sign - "$tmp/plain" || fail "bundle: codesign"
    codesign --verify --strict "$tmp/plain" || fail "bundle: codesign's signature"
    check_plain signed
  fi
else
  case "$err" in *"not a native executable"*) echo "smoke-test: bundle check skipped (not a native executable)" ;; *) fail "bundle: $err" ;; esac
fi

echo "smoke-test: ok"
