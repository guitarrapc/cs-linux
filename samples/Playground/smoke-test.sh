#!/usr/bin/env bash
# Starts the playground, waits for both sandboxes, and runs a C# and a Go program in them.
# Usage: samples/Playground/smoke-test.sh   (needs dotnet, go and curl; pulls the .NET runtime image)
set -euo pipefail
cd "$(dirname "$0")"
port=${PORT:-5080}
dotnet build -c Release >/dev/null
dotnet run -c Release --no-build --urls "http://127.0.0.1:$port" >playground.log 2>&1 &
pid=$!
trap 'kill $pid 2>/dev/null || true' EXIT
url="http://127.0.0.1:$port"
for _ in $(seq 1 300); do
  s=$(curl -fsS "$url/api/status" 2>/dev/null || true)
  if [[ $s == *'"cSharp":{"ready":true'* && $s == *'"cSharpJitAsm":{"ready":true'* && $s == *'"go":{"ready":true'* ]]; then break; fi
  if [[ $s == *'"error":"'* ]]; then echo "$s"; cat playground.log; exit 1; fi
  sleep 1
done
echo "status: $s"

run() { # language code -> response
  jq -n --arg l "$1" --arg c "$2" '{language: $l, code: $c, release: false}' |
    curl -fsS -H 'Content-Type: application/json' -d @- "$url/api/run"
}
expect() { # response jq-filter expected
  got=$(jq -r "$2" <<<"$1")
  if [[ $got != "$3" ]]; then echo "::error::$2: got '$got', want '$3'"; echo "$1"; cat playground.log; exit 1; fi
}

r=$(run csharp 'Console.WriteLine($"{Environment.UserName} {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture} {Enumerable.Range(1, 4).Sum()}");')
echo "$r"
expect "$r" .run.stdout $'app Arm64 10'
expect "$r" .run.exitCode 0

r=$(run csharp 'throw new InvalidOperationException("boom");')
expect "$r" '.run.stderr | startswith("Unhandled exception. System.InvalidOperationException: boom")' true
expect "$r" .run.exitCode 134

r=$(run csharp 'int x = "a";')
expect "$r" '.diagnostics[0].id' CS0029

r=$(run go $'package main\n\nimport (\n\t"fmt"\n\t"os"\n\t"syscall"\n)\n\nfunc main() {\n\tfmt.Println(os.Getuid(), syscall.Reboot(syscall.LINUX_REBOOT_CMD_RESTART))\n}\n')
echo "$r"
expect "$r" .run.stdout $'65534 operation not permitted'

v=$(jq -n '{language: "csharp", code: "Console.WriteLine(1);", release: true, view: "il"}' |
  curl -fsS -H 'Content-Type: application/json' -d @- "$url/api/view")
expect "$v" '.text | contains("call void [System.Console]System.Console::WriteLine(int32)")' true
v=$(jq -n '{language: "csharp", code: "static int Add(int a, int b) => a + b;", release: true, view: "jitasm"}' |
  curl -fsS -H 'Content-Type: application/json' -d @- "$url/api/view")
echo "$v" | jq -r .text | head -30
expect "$v" '.text | contains("Assembly listing for method Program:<<Main>$>g__Add") and contains("add     w0, w0, w1")' true

r=$(run csharp 'new[] { 1, 2 }.Dump("xs");')
expect "$r" .run.stdout $'\x1exs\x1fint[] (2 items)\x1f1\n2\x1e'
f=$(jq -n '{language: "csharp", code: "if(true){Console.WriteLine( 1 );}", release: false}' |
  curl -fsS -H 'Content-Type: application/json' -d @- "$url/api/format")
expect "$f" .text 'if (true) { Console.WriteLine(1); }'
v=$(jq -n '{language: "csharp", code: "Console.WriteLine(1);", release: false, view: "syntax"}' |
  curl -fsS -H 'Content-Type: application/json' -d @- "$url/api/view")
expect "$v" '.text | contains("IdentifierToken [0..7) \"Console\"")' true
v=$(jq -n '{language: "go", code: "package main\n\nfunc main() { println(1) }\n", release: false, view: "asm"}' |
  curl -fsS -H 'Content-Type: application/json' -d @- "$url/api/view")
expect "$v" '.text | contains("main.main STEXT") and contains("\tRET\t")' true
for page in / /go/ /about/; do curl -fsS -o /dev/null "$url$page"; done
echo "playground smoke test passed"
