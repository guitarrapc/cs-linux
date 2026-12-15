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

## 2026-12-15 (later), GitHub's runners: linux-x64 and linux-arm64

The bench workflow on both runners, after the native block JIT got its arm64 back end (#71), W^X
(#70) and Spectre variant 1 address forming (#75). Rulidot's main branch did not build on the runners
that day, so it has no column (its own SDK numbers are in the table below).

- cs-linux 4ce7a4b (NativeAOT), go-linux 3d98a3e (its CLI interprets: its JITs are a library option)

linux-x64, 4 cores (AMD EPYC 9V74):

| | cs-linux | cs-linux --jit=block | go-linux | host |
| --- | --- | --- | --- | --- |
| boot (`true`) | 0.18 | 0.34 | 0.44 | 0.00 |
| shell loop, 100,000 iterations | 11.44 | 1.37 | 11.47 | 0.09 |
| `dd 32M \| sha256sum` | 5.56 | 0.66 | 5.71 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 20.48 | 6.62 | 19.51 | 0.20 |

| | cs-linux | cs-linux --jit=block | go-linux | host |
| --- | --- | --- | --- | --- |
| `dotnet --version` | 0.5 | 0.3 | 0.5 | 0.0 |
| `dotnet new console` | 92.1 | 30.8 | 82.4 | 4.9 |
| `dotnet build` | 186.2 | 82.9 | 166.3 | 1.5 |
| `dotnet run` | 97.8 | 36.4 | 72.6 | 1.0 |

linux-arm64, 4 cores:

| | cs-linux | cs-linux --jit=block | go-linux | host |
| --- | --- | --- | --- | --- |
| boot (`true`) | 0.21 | 0.39 | 0.40 | 0.00 |
| shell loop, 100,000 iterations | 9.17 | 1.70 | 9.17 | 0.12 |
| `dd 32M \| sha256sum` | 6.34 | 0.83 | 6.62 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 24.45 | 7.32 | 23.54 | 0.23 |

| | cs-linux | cs-linux --jit=block | go-linux | host |
| --- | --- | --- | --- | --- |
| `dotnet --version` | 0.6 | 0.4 | 0.6 | 0.0 |
| `dotnet new console` | 94.5 | 35.6 | 87.8 | 8.7 |
| `dotnet build` | 190.5 | 112.9 | 175.7 | 2.0 |
| `dotnet run` | 84.2 | 48.7 | 81.8 | 1.3 |

The first `dotnet new` builds the template engine's caches; a second one in the same machine took 19 s
on the cloud x64 container (50 s the first time). Rulidot's 2.6 s is to be compared with warm runs.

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
