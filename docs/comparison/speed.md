# Speed: cs-linux, go-linux and Rulidot

The same guest workloads on each, side by side, by
[scripts/bench/compare.sh](../../scripts/bench/compare.sh): each time is a whole command (boot, the
workload and the stop), the fastest of three runs, in seconds; "boot" is a command that does nothing.
cs-linux and go-linux run the workloads in an `alpine:3.22` image, Rulidot in its own Alpine distro
image (both BusyBox). The .NET SDK rows run `mcr.microsoft.com/dotnet/sdk:11.0` (linux/arm64) in 2 GiB
of guest memory, each step timed inside the guest, in one machine. The ASP.NET Core rows do the same
with `dotnet new web`, then time `dotnet run` from the host until the app's first answer through a
published port (`-p 18080:8080`), and one more request after it. "host" is the same command run by the
host itself (x64, with its own tools and its own .NET SDK 11).

The [bench workflow](../../.github/workflows/bench.yml) runs the script weekly and by hand (Linux x64,
GitHub's runners), with the SDK rows when asked; its table goes to the run's summary. Results kept here
are added by hand, newest first.

Targets: the .NET SDK steps at a realistic speed first, 70% of the host's speed in the end, and faster
than Rulidot.

## 2026-12-16, ASP.NET Core (`dotnet new web`), 4 cores (Intel Xeon @ 2.3 GHz, a cloud container)

- cs-linux 0179eda (NativeAOT)
- go-linux (main of the day; no JIT)

The ASP.NET Core rows only, one run each, in seconds. "a later request" is the second request, while
the app is still warming up; after a few dozen requests it answers in 5 to 30 ms, and the published port
itself adds about 3 ms (a BusyBox `nc` server answers in that time in every mode).

| | cs-linux | cs-linux --jit=block | cs-linux --jit=block --cpus 4 | go-linux | host |
| --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 113.9 | 38.6 | 45.7 | 90.3 | 1.8 |
| `dotnet build` (web) | 460.9 | 124.0 | 66.5 | 367.7 | 3.4 |
| `dotnet run` to the first response | 153.4 | 47.4 | 28.5 | 138.2 | 0.6 |
| a later request | 0.056 | 0.202 | 0.168 | 0.064 | 0.009 |

Most of the build is the compiler: `Csc` took 67 of the 90 s of a `--jit=block` build
(`-clp:PerformanceSummary`). Roslyn compiles on several threads, which is why more guest CPUs halve it.

## 2026-12-15 (night), Rulidot's SDK script on both, one machine

The SDK rows above and Rulidot's own numbers do not measure the same thing. Rulidot's script
(`eng/a64x/bench/sdk-bench.sh` in its repository) runs with invariant globalization, skips the first-run
experience, restores separately and builds with `--no-restore --disable-build-servers`. Here both ran
that script on the same 4-core Intel Xeon @ 2.3 GHz cloud container with the same linux-arm64 SDK, 11.0.101.

- **cs-linux** 97097ce (#78; NativeAOT), `--jit=block`: `--image mcr.microsoft.com/dotnet/sdk:11.0 -m 2048`
  with the image's `/usr/share/dotnet`. The script's `net10.0` paths read `net11.0`; nothing else changed.
- **Rulidot** 9e4af00 (Release, its default engine: x64 machine code): `--distro debian --mem 2048
  --precompile`, with the same SDK (`dotnet-sdk-11.0.101-linux-arm64`) mounted over 9p, as its docs do.

One run each, in seconds:

| | `--version` | csc (three runs) | The program | `new` | `restore` | `build` | `build --no-incremental` | The app | Whole script |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| cs-linux --jit=block | 0.30 | 10.0, 9.2, 8.6 | 0.52, 0.45 | 10.6 | 17.3 | 42.5 | 43.3 | 0.41 | 143.5 |
| Rulidot | 0.22 | 3.8, 2.6, 2.8 | 0.15, 0.13 | 3.2 | 5.1 | 12.0 | 11.8 | 0.09 | 41.7 |

The same script on the same machine after #90 (shorter x64 code: the state's hot fields in a byte's
displacement, one flags store per conditional branch), cs-linux 800dc36 and Rulidot 9e4af00 in turns,
the second of two rounds (Rulidot's first was a cold start, 56.5 s):

| | `--version` | csc (three runs) | The program | `new` | `restore` | `build` | `build --no-incremental` | The app | Whole script |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| cs-linux --jit=block | 0.23 | 9.1, 8.6, 8.7 | 0.45, 0.41 | 8.9 | 15.5 | 36.5 | 34.7 | 0.25 | 123.7 |
| Rulidot | 0.20 | 3.7, 2.3, 2.8 | 0.15, 0.12 | 3.1 | 5.4 | 11.6 | 11.8 | 0.09 | 41.2 |

About 3.0 times now, from 3.4. Where cs-linux's time goes on that script: 69% of the guest's thread is
translated code, and in it the loads and stores (56% of its bytes: the TLB look-up inline) and the jumps
between regions (a quarter of its samples land on a region's first instruction: a region is left every
7 to 8 guest instructions); 7% is kwemu running blocks not translated yet (some waiting for the native
worker: without the x64 checker, build took about 10% less).

After #93 (on x64 a guest call is also a host call, and a return to where the innermost call returns
is the host's `ret`, which the CPU's return stack predicts), the same script, cs-linux 9366314 with
`CSLINUX_BBJIT_HOSTCALL=0` and without it in turns, two rounds each. The machine ran slower than for the
table above (the same code took 129 s, not 124 s):

| | `new` | `restore` | `build` | `build --no-incremental` | Whole script |
| --- | --- | --- | --- | --- | --- |
| host calls off | 9.6, 10.0 | 18.6, 16.9 | 36.9, 36.2 | 37.9, 35.2 | 129.4, 129.7 |
| host calls on | 8.7, 8.7 | 14.9, 18.7 | 36.4, 34.3 | 36.9, 36.5 | 122.8, 124.2 |

About 5% less on the whole script. Counted with `CSLINUX_BBJIT_TRACE=1` on `dotnet new console` and
`dotnet build`, exits that go through an exit's slot fell from 613 to 348 million and slot misses from 91
to 31 million. On `CsLinux.Bench` (medians of five alternating rounds), `sort` took 10% less and
`spawn` 19% less; `loop` did not change. Checking regions on two native workers at once (tried before
#93) did not pay: without the checker at all, the SDK steps take about 2% less now, within the noise.

- Rulidot is about 3.4 times as fast on every step. That points at the speed of the translated code
  itself, not at any one step: about 6 ns per guest instruction in cs-linux (`perf`), against about
  1.4 ns in Rulidot (its docs: 28.8 billion instructions in about 40 s).
- Rulidot's docs give QEMU's system mode 157 s and its older kwemu JIT 160 s on this script (SDK 10,
  a host like this one). cs-linux is now about as fast as those.
- Rulidot's `new` of 2.6 s, quoted below, is this script's `new`, not a first `dotnet new console` with
  its restore.
- Since #78 the x64 code translates a block after 4 starts instead of 16. A sooner translation now
  pays (new 35.3 to 30.0 s, build 85.4 to 76.5 s in the SDK rows' steps), unlike the threshold of 1
  measured below.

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
