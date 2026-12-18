#!/usr/bin/env bash
# The .NET SDK in its own image (mcr.microsoft.com/dotnet/sdk): dotnet new console, three full
# rebuilds and a run, with the program's output checked (LINQ, Dictionary, strings, and zip round
# trips through System.IO.Compression: zlib-ng and CRC32, which went wrong on arm64 hosts). The
# SDK's processes (MSBuild, the compiler server, the JIT and GC of each) on several guest CPUs found
# what the smaller tests did not: a shared code arena bug that crashed the guest's dotnet within
# seconds on arm64 hosts.
#   scripts/compat-dotnet.sh <path to cslinux> [cslinux options, e.g. --jit=block --cpus 4]
# CSLINUX_COMPAT_SDK: another image (default mcr.microsoft.com/dotnet/sdk:11.0).
set -euo pipefail
bin="${1:?usage: compat-dotnet.sh <cslinux> [options]}"
shift
sdk="${CSLINUX_COMPAT_SDK:-mcr.microsoft.com/dotnet/sdk:11.0}"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

script='set -e
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
t() { s=$(cat /proc/uptime); "$@"; e=$(cat /proc/uptime); echo "compat-dotnet: $* : $(echo "${s%% *} ${e%% *}" | awk "{printf \"%.1f\", \$2-\$1}") s" >&2; }
cd /tmp
t dotnet new console -o app >/dev/null
cd app
cat > Program.cs <<EOF
using System.IO.Compression;
using System.Linq;
var d = Enumerable.Range(1, 200000).ToDictionary(i => i, i => (long)i * i % 1000003);
long sum = 0;
foreach (var kv in d) sum += kv.Value ^ kv.Key;
var s = string.Join(",", Enumerable.Range(0, 2000).Select(i => (i * 7919 % 10007).ToString()));
// zip round trips (System.IO.Compression: zlib-ng, CRC32): deterministic, partly compressible data
var data = new byte[8 << 20];
uint x = 12345;
for (int i = 0; i < data.Length; i++) { x = x * 1103515245 + 12345; data[i] = (byte)((x >> 16) % ((i >> 12) % 64 + 2)); }
long zsum = 0;
for (int round = 0; round < 4; round++)
{
    var ms = new MemoryStream();
    using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        for (int f = 0; f < 8; f++)
        {
            using var e = zip.CreateEntry(\$"f{f}", (CompressionLevel)(f % 3)).Open();
            e.Write(data, f * (1 << 20), 1 << 20);
        }
    ms.Position = 0;
    using var rz = new ZipArchive(ms, ZipArchiveMode.Read);
    foreach (var e in rz.Entries)
    {
        using var st = e.Open();
        var buf = new MemoryStream();
        st.CopyTo(buf);
        var b = buf.ToArray();
        for (int i = 0; i < b.Length; i += 4093) zsum += b[i] * (i + 1);
        zsum += e.Crc32;
    }
}
System.Console.WriteLine(\$"{sum} {s.Length} {s.GetHashCode() != 0} {zsum}");
EOF
dotnet_build() { dotnet build --no-incremental -v q -nologo > /tmp/build.log 2>&1 || { tail -40 /tmp/build.log; return 1; }; }
for i in 1 2 3; do t dotnet_build; done
t dotnet run --no-build
echo "compat-dotnet: done"'

set +e
"$bin" --image "$sdk" -m 3072 --allow '*' --timeout "${CSLINUX_COMPAT_TIMEOUT:-1800}" "$@" -c "$script" 2>&1 | tee "$work/log"
code=${PIPESTATUS[0]}
set -e
[ "$code" = 0 ] || { echo "compat-dotnet: the guest exited with $code" >&2; exit 1; }
grep -q "^compat-dotnet: done$" "$work/log" || { echo "compat-dotnet: no done line" >&2; exit 1; }
grep -q "^100586536269 9778 True 136426328688$" "$work/log" || { echo "compat-dotnet: wrong output (want 100586536269 9778 True 136426328688)" >&2; exit 1; }
if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
  { echo "| step | seconds |"; echo "|---|---|"; sed -n 's/^compat-dotnet: \(.*\) : \([0-9.]*\) s$/| `\1` | \2 |/p' "$work/log"; } >> "$GITHUB_STEP_SUMMARY"
fi
