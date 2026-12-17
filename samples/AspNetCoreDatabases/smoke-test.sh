#!/usr/bin/env bash
# Runs the sample twice on a fresh data directory and checks that it serves, that the notes
# come from PostgreSQL and then from the Valkey cache, and that both servers' data outlive a
# restart. Usage: samples/AspNetCoreDatabases/smoke-test.sh [port]
set -euo pipefail
cd "$(dirname "$0")"
port=${1:-5080}
url=http://127.0.0.1:$port
data=$(mktemp -d)
log=$(mktemp)
trap 'kill $pid 2>/dev/null || true; rm -rf "$data" "$log"' EXIT

dotnet build -c Release -v q -nologo >/dev/null

start() {
  local t0=$SECONDS
  dotnet bin/Release/net11.0/AspNetCoreDatabases.dll --urls "$url" --Guests:DataDirectory="$data" >>"$log" 2>&1 &
  pid=$!
  until curl -sf "$url/api/guests" >/dev/null; do
    kill -0 $pid 2>/dev/null || { cat "$log"; echo "the app exited" >&2; exit 1; }
    (( SECONDS - t0 < 300 )) || { cat "$log"; echo "no answer in 300 s" >&2; exit 1; }
    sleep 0.5
  done
  echo "ready in $(( SECONDS - t0 )) s: $(curl -s "$url/api/guests")"
}

stop() {
  kill -TERM $pid
  wait $pid || true
  grep -q 'valkey: stopped' "$log" && grep -q 'postgres: stopped' "$log" || { cat "$log"; echo "a guest did not stop cleanly" >&2; exit 1; }
}

expect() { # what, got, want
  [[ $2 == *"$3"* ]] || { cat "$log"; echo "$1: got '$2', want '$3'" >&2; exit 1; }
  echo "ok: $1"
}

start
curl -sf -o /dev/null -d text=first "$url/notes"
expect "notes from postgres" "$(curl -sf "$url/api/notes")" '"source":"postgres","notes":[{"id":1,"text":"first"'
expect "notes from valkey" "$(curl -sf "$url/api/notes")" '"source":"valkey"'
expect "first visit" "$(curl -sf "$url/")" '<b>1</b>'
stop

: >"$log"
start
expect "note kept" "$(curl -sf "$url/api/notes")" '"text":"first"'
expect "visits kept" "$(curl -sf "$url/")" '<b>2</b>'
stop
echo PASS
