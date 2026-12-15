# Speed: cs-linux, go-linux and Rulidot

The same guest workloads on each, side by side, by
[scripts/bench/compare.sh](../../scripts/bench/compare.sh): each time is a whole command (boot, the
workload and the stop), the fastest of three runs, in seconds; "boot" is a command that does nothing.
cs-linux and go-linux run the workloads in an `alpine:3.22` image, Rulidot in its own Alpine distro
image (both BusyBox). The .NET SDK rows run `mcr.microsoft.com/dotnet/sdk:11.0` (linux/arm64) in 2 GiB
of guest memory, each step timed inside the guest, in one machine. "host" is the same command run by the
host itself (x64, with its own tools and its own .NET SDK 11).

The [bench workflow](../../.github/workflows/bench.yml) runs the script weekly and by hand (Linux x64,
GitHub's runners), with the SDK rows when asked; its table goes to the run's summary. Results kept here
are added by hand, newest first.

Targets: the .NET SDK steps at a realistic speed first, 70% of the host's speed in the end, and faster
than Rulidot.

## 2026-12-15, 4 cores (Intel Xeon @ 2.3 GHz, a cloud container)

- cs-linux b70c63f (NativeAOT), LinuxWasm2Cs 0.5.2
- go-linux 3d98a3e (no JIT: its JITs need an arm64 host)
- Rulidot 8f0b9aa (`Rulidot.Cli`, Release, its default engine: x64 machine code)

| | cs-linux | cs-linux --jit=block | go-linux | Rulidot | host |
| --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.15 | 0.51 | 0.17 | 1.63 | 0.00 |
| shell loop, 100,000 iterations | 12.59 | 1.38 | 12.50 | 2.23 | 0.08 |
| `dd 32M \| sha256sum` | 4.79 | 0.74 | 4.99 | 1.95 | 0.04 |
| `seq 1000000 \| gzip \| gunzip` | 21.76 | 5.43 | 22.22 | 2.95 | 0.21 |

| | cs-linux | cs-linux --jit=block | go-linux | Rulidot | host |
| --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.6 | 0.6 | 0.5 | | 0.0 |
| `dotnet new console` | 98.4 | 67.5 | 86.9 | 2.6 * | 1.3 |
| `dotnet build` | 203.2 | 216.4 | 176.1 | 10.6 * | 1.5 |
| `dotnet run` | 80.9 | 70.0 | 76.7 | | 0.9 |

\* Rulidot's own numbers (its docs/guest-cpu-engine.md: SDK 10 on Debian over 9p, another 4-core host),
not measured here: its command line does not run OCI images, so the SDK image is not run the same way
yet.

Where the time goes in cs-linux's `dotnet new console` with `--jit=block` (`perf`, NativeAOT): 39% in
translated code, 20% in kwemu (blocks not translated yet, and instructions the translator leaves to it:
floating point, AdvSIMD, system instructions), 16% looking up blocks and filling the TLB between them,
14% translating. Translating sooner makes it slower (a threshold of 1 instead of 16: 95 s), so the
translator has to get cheaper before it can translate everything the first time, as Rulidot does.
