#!/usr/bin/env bash
# Regenerates src/CsLinux.Cli/pgo/cslinux.mibc, the profile the NativeAOT compiler (ILC) uses for
# the cslinux binary (static PGO): it runs scripts/pgo/workload.sh in a guest of a JIT build of
# the CLI with --jit=block, with --jit=none and with --jit=block --cpus 2, records the runtime's instrumented
# tier with dotnet-trace, and turns the traces into one MIBC file with dotnet-pgo.
#   scripts/pgo.sh [<cache dir>]
# The cache dir (default ~/.cache/cslinux-pgo) keeps dotnet-pgo, which is not published as a
# package and is built from dotnet/runtime's sources at the tag of the installed runtime, and
# dotnet-trace. Run it on linux-x64 after a change of the LinuxWasm2Cs package (the translated
# kernel is most of what the profile covers) or of the CPU engine. The profile names methods, so a
# stale one only loses the methods that changed; src/CsLinux.Cli/pgo/README.md says what it holds.
set -euo pipefail
export DOTNET_CLI_TELEMETRY_OPTOUT=1
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/.." && pwd)
cache="${1:-$HOME/.cache/cslinux-pgo}"
mkdir -p "$cache"
cache=$(cd "$cache" && pwd)

runtime=$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" { v = $2 } END { print v }')
[ -n "$runtime" ] || { echo "no Microsoft.NETCore.App runtime found" >&2; exit 1; }
pgo=$(find "$cache/runtime-v$runtime/bin/dotnet-pgo" -name dotnet-pgo.dll 2>/dev/null | head -1 || true)

if [ -z "$pgo" ]; then
  # dotnet-pgo with only the sources it needs and stand-in build files for the repository's
  # Arcade build: a sparse clone at v<runtime>.
  src="$cache/runtime-v$runtime"
  rm -rf "$src"
  git clone -q --depth 1 --filter=blob:none --sparse --branch "v$runtime" https://github.com/dotnet/runtime "$src"
  git -C "$src" sparse-checkout set --no-cone /global.json \
    /src/coreclr/tools/dotnet-pgo/ /src/coreclr/tools/Common/ \
    /src/coreclr/tools/aot/ILCompiler.ReadyToRun/Compiler/ /src/coreclr/tools/aot/ILCompiler.ReadyToRun/IBC/ \
    /src/coreclr/tools/aot/ILCompiler.Reflection.ReadyToRun/ /src/coreclr/tools/aot/ILCompiler.TypeSystem/ \
    /src/libraries/Common/src/
  tfm="net$(echo "$runtime" | cut -d. -f1,2)"
  for d in "$src" "$src/src/coreclr/tools"; do
    cat > "$d/Directory.Build.props" <<EOF
<Project>
  <PropertyGroup>
    <NetCoreAppToolCurrent>$tfm</NetCoreAppToolCurrent>
    <NetCoreAppMinimum>$tfm</NetCoreAppMinimum>
    <LibrariesProjectRoot>$src/src/libraries/</LibrariesProjectRoot>
    <CoreClrProjectRoot>$src/src/coreclr/</CoreClrProjectRoot>
    <RuntimeBinDir>$src/bin/</RuntimeBinDir>
    <TraceEventVersion>3.1.28</TraceEventVersion>
    <SystemCommandLineVersion>2.0.0</SystemCommandLineVersion>
    <DotNetBuildSourceOnly>true</DotNetBuildSourceOnly>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
    <NoWarn>\$(NoWarn);CS1591;CS0618;CS8632;CA1416;SYSLIB0050;CS0436</NoWarn>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
    <EnableNETAnalyzers>false</EnableNETAnalyzers>
  </PropertyGroup>
</Project>
EOF
    echo '<Project></Project>' > "$d/Directory.Build.targets"
  done
  # The tool's apphost shims for other systems are not needed.
  sed -i '/PackAsToolShimRuntimeIdentifiers/d' "$src/src/coreclr/tools/dotnet-pgo/dotnet-pgo.csproj"
  rm -f "$src/global.json"
  dotnet build -c Release -v q -nologo "$src/src/coreclr/tools/dotnet-pgo/dotnet-pgo.csproj" >&2
  pgo=$(find "$src/bin/dotnet-pgo" -name dotnet-pgo.dll | head -1)
fi

trace="$cache/tools/dotnet-trace"
[ -x "$trace" ] || dotnet tool install dotnet-trace --tool-path "$cache/tools" >&2

# A JIT build of the CLI: its instrumented tier is what dotnet-trace records. With the runtime id
# the assemblies are the ones a NativeAOT publish for linux-x64 compiles (LinuxWasm2Cs has its own
# for linux-x64), which the profile must match.
jit="$cache/jit"
rm -rf "$jit"
dotnet build -c Release -v q -nologo -r linux-x64 --no-self-contained -p:PublishAot=false -o "$jit" \
  "$root/src/CsLinux.Cli/CsLinux.Cli.csproj" >&2

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
# The commands without their comments, which -c '...' below would not survive.
script=$(grep -v '^#' "$here/pgo/workload.sh")
run() { # <name> <jit mode> <workload argument> [<cslinux options>]
  cat > "$work/$1.sh" <<EOF
#!/bin/sh
exec dotnet "$jit/cslinux.dll" --jit=$2 ${4:-} -c 'set -- $3
$script'
EOF
  chmod +x "$work/$1.sh"
  # Level 5 (verbose) carries the instrumentation data; the R2R code of the libraries is not
  # instrumented, so ReadyToRun is off.
  DOTNET_TieredPGO=1 DOTNET_ReadyToRun=0 "$trace" collect --show-child-io \
    --providers Microsoft-Windows-DotNETRuntime:0x1E000080018:5 -o "$work/$1.nettrace" -- "$work/$1.sh" > "$work/$1.log"
  grep -q WORKLOAD-DONE "$work/$1.log" || { cat "$work/$1.log" >&2; echo "the $1 workload failed" >&2; exit 1; }
  dotnet "$pgo" create-mibc -t "$work/$1.nettrace" -o "$work/$1.mibc" -r "$jit/*.dll" "${exclude[@]}" \
    -r "$(dirname "$(readlink -f "$(command -v dotnet)")")/shared/Microsoft.NETCore.App/$runtime/*.dll" >&2
}
# The interpreter's dispatch function (kw_run) stays without a profile: its code was tuned by hand
# through wasm2cs's options, and with a profile its shell loop ran 1-8% slower.
exclude=(--exclude-methods 'kw_run')
run block block 1
run none none 3
# The kernel of --cpus N is another translation of the kernel (KernelSmp), with methods of its own.
run smp block 3 "--cpus 2"

out="$root/src/CsLinux.Cli/pgo"
mkdir -p "$out"
dotnet "$pgo" merge -i "$work/block.mibc" -i "$work/none.mibc" -i "$work/smp.mibc" -o "$out/cslinux.mibc" >&2
kernel=$(sed -n 's/.*Include="LinuxWasm2Cs" Version="\([^"]*\)".*/\1/p' "$root"/src/*/*.csproj | head -1)
printf 'LinuxWasm2Cs %s\n.NET runtime %s\n' "$kernel" "$runtime" > "$out/cslinux.mibc.txt"
echo "wrote $out/cslinux.mibc ($(stat -c %s "$out/cslinux.mibc") bytes) for LinuxWasm2Cs $kernel"
