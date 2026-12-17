# Static PGO profile

`cslinux.mibc` is a profile of the CLI that the NativeAOT compiler (ILC) uses when it
publishes the `cslinux` binary: with it, ILC knows which branches the code takes and which
methods are hot, and lays out and optimizes the native code by that. Most of what it covers is
the translated kernel of the LinuxWasm2Cs package and the CPU engine.

[`scripts/pgo.sh`](../../../scripts/pgo.sh) makes it. It builds the CLI for the JIT, runs the
shell commands of [`scripts/pgo/workload.sh`](../../../scripts/pgo/workload.sh) in a guest with
`--jit=block`, with `--jit=none` and with `--jit=block --cpus 2` (the kernel of `--cpus N`
is a translation of its own), records the runtime's instrumented code with
`dotnet-trace`, and turns the traces into one file with `dotnet-pgo` (which is built from
dotnet/runtime's sources at the tag of the installed runtime, as it is not published as a
package). `cslinux.mibc.txt` names the LinuxWasm2Cs package and the .NET runtime it was made
with.

Run `scripts/pgo.sh` on linux-x64 and commit both files when the LinuxWasm2Cs package changes,
or after a larger change of the CPU engine. The profile is data about IL methods, so the one
file serves every target, and a stale profile is still safe: ILC uses what matches and compiles
the rest of the methods as it would without one.

`-p:CslinuxPgo=false` publishes without the profile.

The interpreter's dispatch function (`kw_run`) is left out of the profile: its code is
tuned through wasm2cs's options, and with a profile the interpreter's shell loop ran 1-8%
slower.

Measured on a cloud x64 machine (4 cores, LinuxWasm2Cs 0.12.0, shortest of 5 to 9 interleaved
runs, two or three rounds, against the same build without the profile):

| workload | mode | change |
| --- | --- | --- |
| 4000 × `/bin/true` | `--jit=block` | -15 to -17% |
| `find /`, 150 times | `--jit=block` | -4 to -7% |
| 2.6 GB through a pipe | `--jit=block` | -4 to -11% |
| small files, `cat` of a 100 MB file | `--jit=block` | -4 to +3% |
| `sha256sum` of 4 MB | `--jit=none` | -11 to -16% |
| shell loop, 20,000 iterations | `--jit=none` | within ±5% (noise of the build) |
| `gzip`, `awk`, `sort` (not in the profile) | both | within ±15% (noise), no steady change |

With `--cpus 2` the profile of the SMP kernel made 4000 × `/bin/true` 8-12% faster, small
files 8-14% and `find /` 1-6% (two rounds; the pipe varied too much between runs to tell).
