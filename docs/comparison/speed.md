# Speed: cs-linux, go-linux, Rulidot and kakuji

The same guest workloads on each tool, with each of its engines, side by side. Charts show the total of a
table's workloads; the tables are under "Table". Lower is better everywhere.

| | interpreter | JIT | hypervisor |
| --- | --- | --- | --- |
| cs-linux | `--jit=none` (kwemu, the kernel's own) | `--jit=block` (BasicBlockJIT; the CLI's default) | `--hypervisor`: macOS on Apple silicon, one CPU |
| go-linux | its CLI (kwemu) | BasicBlockJIT (a library option, arm64 Linux and macOS hosts only; the bench builds the CLI with [golinux-jit.patch](../../scripts/bench/golinux-jit.patch)) | none |
| Rulidot | `RULIDOT_CPU_BACKEND=none` (its own interpreter) | its default engine (x64 or arm64 machine code) | `--hypervisor`: KVM on Linux x64, WHP on Windows, Hypervisor.framework on macOS |
| kakuji | `kakuji run` (an AArch64 interpreter in Rust, its only engine; the release binary) | none | none |

How it is measured ([scripts/bench/compare.sh](../../scripts/bench/compare.sh)):

- Each time is a whole command (boot, the workload, the stop), in seconds; "boot" runs `true`. Short workloads:
  the fastest of three runs, the columns taking turns. The .NET SDK rows: one run, each step timed inside the
  guest.
- Every tool runs the same images: `alpine:3.22` for the shell rows, `mcr.microsoft.com/dotnet/sdk:11.0`
  (linux/arm64, 2 GiB of guest memory) for the SDK rows. cs-linux and Rulidot (`rulic`) are Native AOT builds.
- The ASP.NET Core rows run `dotnet new web`, its build, and `dotnet run` until the first answer through a
  published port; "a later request" is the next one.
- "host" is the same command on the host itself, with its own tools and .NET SDK.
- The SDK rows vary by up to 2× from run to run on cs-linux: `dotnet new` starts an MSBuild server
  (`MSBuild /nologo /nodemode:8`), which sometimes does not survive under cs-linux. When it does, `dotnet build`
  and `dotnet run` go back and forth between two processes, and `dotnet run` takes 12-14 s instead of 6.3 s on a
  4-core cloud x64 container (Rulidot keeps the server every time: 4.9 s). `DOTNET_CLI_USE_MSBUILD_SERVER=0`
  shows the other case. A single run of these rows can show either one.
- The [bench workflow](../../.github/workflows/bench.yml) runs it weekly and by hand on GitHub's linux-x64 and
  linux-arm64 runners; its summary has these charts. [scripts/bench/charts.py](../../scripts/bench/charts.py)
  turns the script's tables into them.

Targets: the .NET SDK steps at a realistic speed first, 70% of the host's speed in the end, and faster than
Rulidot.

## Size

What each tool weighs on disk, linux-x64, measured 2026-12-19 in a cloud container. One executable each, the
kernel inside; cs-linux's carries two translated kernels (UP, and SMP for `--cpus`), Rulidot's two as well.

| | executable | stripped | gzip -9 | installed as a .NET tool |
| --- | ---: | ---: | ---: | ---: |
| cs-linux (this repository, NativeAOT) | 44.4 MB | (is) | 23.9 MB | 94 MB |
| cs-linux nightly-20261219 | 48.2 MB | (is) | 24.4 MB | ― |
| cs-linux 0.1.0-rc.3 (NuGet) | 50.0 MB | (is) | ― | 157 MB |
| go-linux 063ee59 (`go build ./cmd/golinux`, no release binaries) | 91.4 MB | 61.2 MB (`-ldflags="-s -w"`) | 25.5 MB | ― |
| Rulidot `rulic` 0.2.0 (NuGet, Native AOT) | 54.9 MB | (is) | 25.8 MB | 108 MB |
| kakuji v0.1.0 (release) | 35.5 MB | (is) | 15.8 MB | ― |

- "installed as a .NET tool": `dotnet tool install --tool-path`, the whole directory. The tool's store keeps the
  extracted files and two copies of the package's `.nupkg`, so it is about the executable plus twice the
  compressed package. Up to 0.1.0-rc.3 cs-linux's package also carried the native debug symbols (`cslinux.dbg`,
  37 MB); now the publish directory has none.
- What makes up cs-linux's executable: the two kernels' machine code (11.0 MB UP, 13.2 MB SMP; kwemu's own JIT, which NativeAOT never enters, is left out of both), the .NET
  libraries it uses (about 8 MB with their metadata and type data), cs-linux itself (1 MB of code), and the
  embedded files (2.7 MB: the kernels' data, the initramfs, the guest's end of host programs and the display
  viewer's scripts, the last two deflated at build time). The UP kernel stays: running the SMP kernel on one CPU
  instead took 75 ms more to start and twice as long per system call.

## Time to the first result, embedded

A program that embeds the library starts one machine of the base system, waits for its first command's output
(`uname -m`), then runs a second command: one machine per process, as a function's cold start runs it
([scripts/bench/embed.sh](../../scripts/bench/embed.sh), medians of five processes, milliseconds; "in program"
from the program's `main`, "whole process" with the runtime's start). cs-linux starts from a boot template by
default ([docs/speed.md](../speed.md#time-to-the-first-result)); "boots" is `CSLINUX_TEMPLATE=0`. The bench
workflow adds this table to each run.

### 2026-12-20 (ReadyToRun CsLinux.Core, #266), GitHub's runners (ubuntu-24.04 x64 and arm64)

cs-linux cc9f57e, LinuxWasm2Cs 0.19.0, go-linux v0.2.0, bench run 50577823277. The CsLinux package now carries
CsLinux.Core compiled ahead of time for linux-x64 and linux-arm64, and a first command's async methods no longer
JIT-compile framework code ([docs/speed.md](../speed.md#time-to-the-first-result)): the JIT host from a template went
from 87 to 72 ms on x64 (whole process; go-linux 53 then, 76 now) and from 110 to 74 ms on arm64 (go-linux 70, 73).
Runners differ from run to run: the x64 rows are of the job's second attempt (Xeon Platinum 8573C); its first, on an
EPYC 7763, had 41 / 110 ms (NativeAOT / JIT from a template) against go-linux's 89.

```mermaid
xychart-beta horizontal
  title "linux-x64: new machine to its first result, whole process (ms, lower is better)"
  x-axis ["cs-linux NativeAOT, template", "cs-linux NativeAOT, boots", "cs-linux JIT, template", "cs-linux JIT, boots", "go-linux"]
  y-axis "milliseconds" 0 --> 200
  bar [32, 100, 72, 168, 76]
```

```mermaid
xychart-beta horizontal
  title "linux-arm64: new machine to its first result, whole process (ms, lower is better)"
  x-axis ["cs-linux NativeAOT, template", "cs-linux NativeAOT, boots", "cs-linux JIT, template", "cs-linux JIT, boots", "go-linux"]
  y-axis "milliseconds" 0 --> 200
  bar [28, 88, 74, 165, 73]
```

<details><summary>Tables (milliseconds)</summary>

linux-x64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 23.1 | 32 | 1.4 |
| cs-linux NativeAOT | boots | 90.5 | 100 | 1.3 |
| cs-linux JIT | from a template | 43.4 | 72 | 2.0 |
| cs-linux JIT | boots | 134.6 | 168 | 2.6 |
| go-linux | boots | 68.1 | 76 | 1.2 |

linux-arm64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 19.8 | 28 | 1.3 |
| cs-linux NativeAOT | boots | 80.1 | 88 | 1.2 |
| cs-linux JIT | from a template | 46.0 | 74 | 2.0 |
| cs-linux JIT | boots | 133.4 | 165 | 2.7 |
| go-linux | boots | 64.0 | 73 | 1.4 |

</details>

### 2026-12-19 (LinuxWasm2Cs 0.18.0), GitHub's runners (ubuntu-24.04 x64 and arm64)

cs-linux 19835f9, LinuxWasm2Cs 0.18.0 (ReadyToRun kernel for linux-arm64 too), go-linux v0.2.0, bench run
50535687517. On arm64 the JIT host from a template went from 567 to 110 ms (whole process), booting from 1271
to 191 ms.

```mermaid
xychart-beta horizontal
  title "linux-arm64: new machine to its first result, whole process (ms, lower is better)"
  x-axis ["cs-linux NativeAOT, template", "cs-linux NativeAOT, boots", "cs-linux JIT, template", "cs-linux JIT, boots", "go-linux"]
  y-axis "milliseconds" 0 --> 200
  bar [21, 89, 110, 191, 70]
```

```mermaid
xychart-beta horizontal
  title "linux-x64: new machine to its first result, whole process (ms, lower is better)"
  x-axis ["cs-linux NativeAOT, template", "cs-linux NativeAOT, boots", "cs-linux JIT, template", "cs-linux JIT, boots", "go-linux"]
  y-axis "milliseconds" 0 --> 200
  bar [25, 74, 87, 148, 53]
```

<details><summary>Tables (milliseconds)</summary>

linux-arm64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 15.0 | 21 | 1.2 |
| cs-linux NativeAOT | boots | 81.8 | 89 | 1.1 |
| cs-linux JIT | from a template | 78.4 | 110 | 2.6 |
| cs-linux JIT | boots | 157.2 | 191 | 4.1 |
| go-linux | boots | 61.9 | 70 | 1.3 |

linux-x64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 15.4 | 25 | 0.9 |
| cs-linux NativeAOT | boots | 63.8 | 74 | 0.8 |
| cs-linux JIT | from a template | 56.4 | 87 | 1.5 |
| cs-linux JIT | boots | 116.9 | 148 | 3.0 |
| go-linux | boots | 45.2 | 53 | 0.7 |

</details>

### 2026-12-19 (LinuxWasm2Cs 0.17.0), GitHub's runners (ubuntu-24.04 x64 and arm64)

cs-linux 192d4ba (after #247), LinuxWasm2Cs 0.17.0, go-linux v0.2.0, from the bench workflow (run 50525611255). The arm64
JIT rows show the kernel compiled by the JIT: LinuxWasm2Cs 0.17.0 has a ReadyToRun kernel for linux-x64 only
(0.18.0 adds linux-arm64).

```mermaid
xychart-beta horizontal
  title "linux-x64: new machine to its first result, whole process (ms, lower is better)"
  x-axis ["cs-linux NativeAOT, template", "cs-linux NativeAOT, boots", "cs-linux JIT, template", "cs-linux JIT, boots", "go-linux"]
  y-axis "milliseconds" 0 --> 200
  bar [29, 91, 106, 183, 66]
```

```mermaid
xychart-beta horizontal
  title "linux-arm64: new machine to its first result, whole process (ms, lower is better)"
  x-axis ["cs-linux NativeAOT, template", "cs-linux NativeAOT, boots", "cs-linux JIT, template", "cs-linux JIT, boots", "go-linux"]
  y-axis "milliseconds" 0 --> 1300
  bar [25, 97, 567, 1271, 72]
```

<details><summary>Tables (milliseconds)</summary>

linux-x64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 20.0 | 29 | 1.2 |
| cs-linux NativeAOT | boots | 79.9 | 91 | 1.1 |
| cs-linux JIT | from a template | 70.3 | 106 | 2.1 |
| cs-linux JIT | boots | 146.1 | 183 | 2.6 |
| go-linux | boots | 57.0 | 66 | 0.9 |

linux-arm64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 18.1 | 25 | 1.3 |
| cs-linux NativeAOT | boots | 89.0 | 97 | 1.2 |
| cs-linux JIT | from a template | 528.8 | 567 | 7.1 |
| cs-linux JIT | boots | 1232.2 | 1271 | 5.7 |
| go-linux | boots | 64.1 | 72 | 1.4 |

</details>

### 2026-12-19 (later), a cloud container (x64, 4 cores), templates mapped

cs-linux with boot templates mapped copy-on-write instead of copied (#247), go-linux 063ee59.

```mermaid
xychart-beta horizontal
  title "New machine to its first result, whole process (ms, lower is better)"
  x-axis ["cs-linux NativeAOT, template", "cs-linux NativeAOT, boots", "cs-linux JIT, template", "cs-linux JIT, boots", "go-linux"]
  y-axis "milliseconds" 0 --> 200
  bar [21, 92, 119, 197, 76]
```

<details><summary>Table (milliseconds)</summary>

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 13.4 | 21 | 1.2 |
| cs-linux NativeAOT | boots | 82.7 | 92 | 1.2 |
| cs-linux JIT | from a template | 85.9 | 119 | 3.9 |
| cs-linux JIT | boots | 163.4 | 197 | 3.3 |
| go-linux | boots | 68.4 | 76 | 1.5 |

</details>

### 2026-12-19, a cloud container (x64, 4 cores)

cs-linux 48c9545 (#244: templates copied into the machine's memory), go-linux 063ee59.

<details><summary>Table (milliseconds)</summary>

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 35.6 | 44 | 1.3 |
| cs-linux NativeAOT | boots | 86.0 | 95 | 1.2 |
| cs-linux JIT | from a template | 104.1 | 134 | 2.3 |
| cs-linux JIT | boots | 156.9 | 189 | 3.9 |
| go-linux | boots | 59.5 | 66 | 1.3 |

</details>

- Under NativeAOT, a machine from a template gives its first result in about a fifth to a third of go-linux's time (13 against 68 ms here, 18-20 against 57-64 ms on GitHub's runners). Booting,
  cs-linux and go-linux run the same kernel and base system on the same interpreter (kwemu), and the boot
  takes about as long.
- Under the JIT (`dotnet run`, a test host), .NET's own start (about 30 ms) and compiling cs-linux's methods
  add 50-100 ms. The kernel is compiled ahead of time (ReadyToRun) for linux-x64 and, since LinuxWasm2Cs
  0.18.0, linux-arm64. On other platforms (macOS, Windows) the JIT compiles the kernel's boot path too, and
  the first result takes about half a second from a template, more than a second booting. Publish NativeAOT for
  a function's cold start.
- Rulidot and kakuji are not in this table yet. Rulidot embeds through `LinuxMachine` (with `Precompile`); kakuji
  is driven as a child process over JSON lines.

## 2026-12-19 (late), GitHub's runners, Rulidot e63131e

After Rulidot's `#78` to `#88` (an in-kernel TCP relay for connections into the guest, fewer 9P allocations, a
sandbox template that keeps its agent running). cs-linux a9a372d, go-linux 063ee59, Rulidot e63131e (`rulic`,
Native AOT), kakuji v0.1.0 (release), [bench run 50549447195](https://github.com/guitarrapc/cs-linux/actions/runs/50549447195).
The x64 runner was an AMD EPYC 7763 this time (the run below had an EPYC 9V74), so compare the columns within
the run, not rows with the runs below.

### GitHub's linux-x64 runner (AMD EPYC 7763, 4 cores)

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 63
  bar [59.81, 4.44, 58.02, 26.04, 3.68, 3.2, 59.5, 0.43]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.07 | 0.08 | 0.27 | 0.06 | 0.07 | 0.09 | 0.52 | 0.00 |
| shell loop, 100,000 iterations | 16.96 | 1.31 | 16.05 | 8.46 | 0.95 | 0.80 | 16.94 | 0.13 |
| `dd 32M \| sha256sum` | 6.25 | 0.48 | 7.16 | 2.86 | 0.71 | 0.81 | 8.90 | 0.04 |
| `seq 1000000 \| gzip \| gunzip` | 36.60 | 2.65 | 34.81 | 14.72 | 2.02 | 1.59 | 33.66 | 0.26 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 510
  bar [393.1, 84.8, 486, 168, 29.9, 28.9, 7.6]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.7 | 0.4 | 0.7 | 0.4 | 0.1 | 0.2 | 1.2 | 0.0 |
| `dotnet new console` | 82.2 | 20.6 | 120.1 | 49.6 | 9.9 | 8.0 | dotnet FAIL | 4.5 |
| `dotnet build` | 215.7 | 36.5 | 239.3 | 70.6 | 12.3 | 14.4 | FAIL | 1.9 |
| `dotnet run` | 95.2 | 27.7 | 126.6 | 47.8 | 7.7 | 6.5 | FAIL | 1.2 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 648
  bar [594.7, 120.1, 617.2, 195.9, 34.5, 32.2, 85.6, 7.8]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 87.9 | 23.1 | 127.9 | 38.1 | 10.4 | 9.4 | FAIL | 24.2 | 1.5 |
| `dotnet build` (web) | 383.5 | 72.4 | 336.9 | 114.5 | 17.1 | 15.8 | FAIL | 41.1 | 4.0 |
| `dotnet run` to the first response | 123.3 | 24.6 | 152.4 | 43.3 | 7.0 | 7.0 | FAIL | 20.3 | 2.3 |
| a later request | 0.037 | 0.209 | 0.032 | 0.051 | 0.020 | 0.016 | FAIL | 0.148 | 0.013 |

</details>

### GitHub's linux-arm64 runner (4 cores)

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 30
  bar [28.42, 2.29, 28.39, 3.91, 14.36, 1.71, 26.11, 0.31]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.03 | 0.04 | 0.20 | 0.46 | 0.05 | 0.06 | 0.24 | 0.00 |
| shell loop, 100,000 iterations | 6.72 | 0.70 | 6.60 | 1.31 | 3.32 | 0.47 | 6.62 | 0.09 |
| `dd 32M \| sha256sum` | 4.21 | 0.25 | 4.68 | 0.76 | 2.85 | 0.21 | 4.93 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 17.49 | 1.34 | 17.11 | 1.84 | 8.19 | 1.03 | 14.56 | 0.19 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 323
  bar [212.2, 35.8, 211.6, 307.5, 78.8, 17.2, 6.5]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.4 | 0.1 | 0.4 | 0.4 | 0.2 | 0.1 | 0.6 | 0.0 |
| `dotnet new console` | 56.9 | 10.0 | 55.1 | 40.0 | 19.4 | 5.3 | dotnet FAIL | 5.0 |
| `dotnet build` | 104.5 | 14.6 | 102.2 | 198.1 | 36.9 | 8.3 | FAIL | 0.9 |
| `dotnet run` | 50.8 | 11.2 | 54.3 | 69.4 | 22.5 | 3.6 | FAIL | 0.6 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 289
  bar [274.9, 47.4, 267.1, 209.5, 87.5, 19.7, 37.5, 4.4]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 60.4 | 10.8 | 58.3 | 42.7 | 20.4 | 6.5 | FAIL | 11.1 | 0.9 |
| `dotnet build` (web) | 162.0 | 27.1 | 157.4 | 134.4 | 56.6 | 9.7 | FAIL | 19.0 | 2.4 |
| `dotnet run` to the first response | 52.5 | 9.5 | 51.4 | 32.4 | 10.5 | 3.5 | FAIL | 7.4 | 1.1 |
| a later request | 0.026 | 0.047 | 0.053 | 0.130 | 0.022 | 0.010 | FAIL | 0.043 | 0.005 |

</details>

### Where cs-linux stands

- **Rulidot's JIT is still ahead on most rows**: the .NET SDK rows take it 29.9 s against cs-linux's 84.8 s on
  x64 (2.8×) and 17.2 against 35.8 s on arm64 (2.1×); the ASP.NET Core rows 34.5 against 120.1 s (3.5×) and 19.7
  against 47.4 s (2.4×); the shell rows 3.68 against 4.44 s (1.2×) and 1.71 against 2.29 s (1.3×), closer than
  in the run below (1.5×, 1.6×).
- **cs-linux is ahead on two rows for the first time**: `dd 32M | sha256sum` with the JIT on x64 (0.48 s against
  Rulidot's 0.71 s; its hypervisor 0.81 s) and boot on arm64 (0.04 s against 0.06 s; boot templates, #244).
  x64 boot is 0.08 against 0.07 s.
- Interpreters: Rulidot's own is 2.3× as fast as kwemu on the x64 shell rows and 2.0× on arm64; kakuji's
  interpreter now matches kwemu (59.5 against 59.8 s on x64) and is ahead of it on arm64 (26.1 against
  28.4 s; `gzip` 14.6 against 17.5 s).
- Against go-linux: cs-linux's JIT is 1.7 times as fast on the arm64 shell rows and 8.6 times on the SDK rows.
- Closing the gap with Rulidot: [#224](https://github.com/guitarrapc/cs-linux/issues/224).

## 2026-12-19, GitHub's runners, Rulidot 8e56204

After Rulidot's `#70` to `#77` (its interpreter's dispatch and allocations, SHA-256 and other forms in its
interpreter and CIL, SIMD absolute differences, a smaller Native AOT executable, container pages written ahead).
cs-linux 68255e9, go-linux 063ee59, Rulidot 8e56204 (`rulic`, Native AOT),
[bench run 50506211999](https://github.com/guitarrapc/cs-linux/actions/runs/50506211999). The x64 runner was an
AMD EPYC 9V74 this time, so compare the columns within the run, not rows with the runs below.

### GitHub's linux-x64 runner (AMD EPYC 9V74, 4 cores)


```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 39
  bar [35.54, 3.82, 36.93, 16.3, 2.62, 1.96, 0.33]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.15 | 0.16 | 0.44 | 0.10 | 0.10 | 0.11 | 0.00 |
| shell loop, 100,000 iterations | 10.93 | 1.12 | 11.45 | 5.36 | 0.71 | 0.50 | 0.10 |
| `dd 32M \| sha256sum` | 5.34 | 0.54 | 5.69 | 2.50 | 0.46 | 0.44 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 19.27 | 2.16 | 19.79 | 8.44 | 1.45 | 1.02 | 0.20 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 321
  bar [299.6, 57.8, 305.4, 100, 21.3, 17.3, 7.3]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.5 | 0.3 | 0.5 | 0.3 | 0.1 | 0.1 | 0.0 |
| `dotnet new console` | 79.5 | 15.0 | 81.2 | 23.8 | 7.6 | 6.4 | 4.9 |
| `dotnet build` | 154.5 | 25.5 | 154.3 | 48.0 | 9.7 | 7.9 | 1.5 |
| `dotnet run` | 65.6 | 17.3 | 69.9 | 28.2 | 4.0 | 3.0 | 0.9 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 401
  bar [350.4, 57.3, 382.1, 127.9, 27.1, 19.7, 61, 5.2]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 53.7 | 15.8 | 86.3 | 24.8 | 7.7 | 5.7 | 18.0 | 1.4 |
| `dotnet build` (web) | 219.2 | 33.4 | 221.2 | 72.4 | 12.8 | 10.0 | 30.7 | 2.6 |
| `dotnet run` to the first response | 77.5 | 8.1 | 74.6 | 30.7 | 6.6 | 4.0 | 12.3 | 1.2 |
| a later request | 0.026 | 0.055 | 0.028 | 0.020 | 0.031 | 0.019 | 0.102 | 0.010 |

</details>

### GitHub's linux-arm64 runner (4 cores)


```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 41
  bar [36.28, 3.74, 39.25, 5.99, 17.62, 2.38, 0.38]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.15 | 0.16 | 0.34 | 0.84 | 0.07 | 0.08 | 0.00 |
| shell loop, 100,000 iterations | 8.30 | 1.16 | 9.12 | 1.98 | 4.20 | 0.68 | 0.12 |
| `dd 32M \| sha256sum` | 5.84 | 0.53 | 6.58 | 1.21 | 3.03 | 0.28 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 22.14 | 2.05 | 23.55 | 2.80 | 10.39 | 1.42 | 0.23 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 389
  bar [316, 82.9, 370.8, 358.1, 112.9, 37.3, 13.4]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.5 | 0.3 | 0.6 | 0.7 | 0.3 | 0.1 | 0.0 |
| `dotnet new console` | 80.8 | 18.6 | 89.8 | 62.0 | 25.3 | 11.1 | 10.1 |
| `dotnet build` | 160.1 | 40.9 | 177.3 | 217.9 | 52.6 | 16.3 | 2.0 |
| `dotnet run` | 75.1 | 23.4 | 103.7 | 78.2 | 35.0 | 9.9 | 1.3 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 458
  bar [409.5, 72.8, 433.3, 436.6, 130.1, 36.2, 71.9, 9.1]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 90.5 | 18.9 | 99.8 | 66.3 | 26.4 | 11.0 | 23.2 | 1.8 |
| `dotnet build` (web) | 237.6 | 44.3 | 245.3 | 302.3 | 73.1 | 19.0 | 35.6 | 4.9 |
| `dotnet run` to the first response | 81.4 | 9.6 | 88.2 | 68.0 | 30.6 | 6.2 | 13.1 | 2.4 |
| a later request | 0.029 | 0.063 | 0.051 | 0.216 | 0.094 | 0.035 | 0.170 | 0.008 |

</details>

### Where cs-linux stands

- **Rulidot is ahead with every engine**, more so than on 12-18 with its interpreter. JIT: the .NET SDK rows
  take Rulidot 21.3 s against cs-linux's 57.8 s on x64 (2.7×) and 37.3 against 82.9 s on arm64 (2.2×); the
  ASP.NET Core rows 27.1 against 57.3 s (2.1×) and 36.2 against 72.8 s (2.0×); the shell rows 2.62 against
  3.82 s (1.5×) and 2.38 against 3.74 s (1.6×). Interpreter: the shell rows 16.3 against 35.5 s on x64 (2.2×;
  `sha256sum` 2.1× since Rulidot's `#73`) and 17.6 against 36.3 s on arm64 (2.1×), the SDK rows 100.0 against
  299.6 s (3.0×). cs-linux's interpreter is still kwemu, the kernel's own; Rulidot's is its own decoded-form
  interpreter ([rulidot-cs-linux.md](rulidot-cs-linux.md#where-rulidots-speed-comes-from)).
- Against go-linux: cs-linux's JIT is 1.6 times as fast on the arm64 shell rows and 6 times on the SDK rows;
  the interpreters (both kwemu) are within a few percent of each other.
- Closing the gap with Rulidot: [#224](https://github.com/guitarrapc/cs-linux/issues/224).

## 2026-12-19, a cloud container (x64), kakuji v0.1.0

The first measurement of nwtgck/kakuji: its release binary (v0.1.0, `kakuji-linux-x86_64`) next to cs-linux
(68255e9 with the free page reporting change, which leaves the CPU alone; Native AOT) in a 4-core x64 cloud container (Intel Xeon), `docker.io/library/alpine:3.22`, the
fastest of two runs. kakuji has one engine, an interpreter: it is about 20 to 50% slower than cs-linux's
interpreter here, and its boot (0.37 s) includes its worker processes' start. The weekly bench run will add it
on GitHub's runners next to go-linux and Rulidot.

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 44
  bar [32.27, 3.36, 41.46, 0.31]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | kakuji interpreter | host |
| --- | --- | --- | --- | --- |
| boot (`true`) | 0.13 | 0.13 | 0.37 | 0.00 |
| shell loop, 100,000 iterations | 11.31 | 1.16 | 13.85 | 0.08 |
| `dd 32M \| sha256sum` | 3.95 | 0.44 | 5.93 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 17.01 | 1.76 | 21.68 | 0.20 |

</details>


## 2026-12-18 (night), GitHub's runners, Rulidot 69f25d8

After Rulidot's `#62` to `#69` (start-up and restore work, sound, macOS hypervisor lanes and stretches).
cs-linux 069999f, go-linux 4ea7def (v0.2.0), Rulidot 69f25d8 (`rulic`, Native AOT),
[bench run 50404604097](https://github.com/guitarrapc/cs-linux/actions/runs/50404604097). The x64 runner was an
Intel Xeon 6973P-C this time (an AMD EPYC 7763 in the afternoon's run), so the two runs are not comparable
row by row; compare the columns within a run. macOS was not measured again: Rulidot's macOS changes are in its
hypervisor's efficiency mode, which these workloads do not use (they run its default, latency mode).

### GitHub's linux-x64 runner (Intel Xeon 6973P-C, 4 cores)

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 42
  bar [33.56, 3.62, 39.79, 19.12, 2.49, 2.05, 0.31]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.14 | 0.15 | 0.44 | 0.10 | 0.11 | 0.12 | 0.00 |
| shell loop, 100,000 iterations | 12.00 | 1.25 | 13.18 | 7.49 | 0.70 | 0.49 | 0.09 |
| `dd 32M \| sha256sum` | 4.23 | 0.51 | 5.63 | 3.97 | 0.41 | 0.46 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 17.33 | 1.86 | 20.98 | 7.66 | 1.38 | 1.10 | 0.19 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 356
  bar [319.8, 63, 339, 112.5, 22.2, 20.7, 5.7]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.4 | 0.3 | 0.5 | 0.3 | 0.1 | 0.1 | 0.0 |
| `dotnet new console` | 83.2 | 14.7 | 88.8 | 27.1 | 8.2 | 7.7 | 3.5 |
| `dotnet build` | 168.8 | 30.7 | 175.3 | 52.8 | 9.8 | 8.5 | 1.4 |
| `dotnet run` | 67.8 | 17.6 | 74.9 | 32.6 | 4.2 | 4.5 | 0.8 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 436
  bar [399.4, 62.7, 415, 141.7, 28.1, 25.6, 66.3, 6.4]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 89.1 | 15.4 | 91.2 | 29.1 | 8.1 | 7.8 | 18.9 | 1.2 |
| `dotnet build` (web) | 236.4 | 35.2 | 241.0 | 95.9 | 13.8 | 12.5 | 32.2 | 3.5 |
| `dotnet run` to the first response | 73.9 | 12.1 | 82.8 | 16.7 | 6.2 | 5.3 | 15.2 | 1.7 |
| a later request | 0.044 | 0.085 | 0.062 | 0.107 | 0.026 | 0.025 | 0.287 | 0.009 |

</details>

### GitHub's linux-arm64 runner (4 cores)

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 30
  bar [28.66, 2.68, 28.33, 3.9, 16.5, 1.73, 0.3]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.10 | 0.11 | 0.20 | 0.47 | 0.06 | 0.06 | 0.00 |
| shell loop, 100,000 iterations | 6.78 | 0.84 | 6.56 | 1.29 | 3.44 | 0.48 | 0.09 |
| `dd 32M \| sha256sum` | 4.31 | 0.37 | 4.65 | 0.76 | 3.91 | 0.22 | 0.02 |
| `seq 1000000 \| gzip \| gunzip` | 17.57 | 1.47 | 17.12 | 1.85 | 9.15 | 1.03 | 0.19 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 355
  bar [216.7, 31.2, 214.2, 338.4, 82.1, 15.8, 6.1]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.4 | 0.2 | 0.4 | 0.4 | 0.2 | 0.1 | 0.0 |
| `dotnet new console` | 57.1 | 10.3 | 55.1 | 40.5 | 20.8 | 5.8 | 4.6 |
| `dotnet build` | 105.3 | 13.4 | 103.0 | 203.7 | 38.1 | 7.3 | 0.9 |
| `dotnet run` | 54.3 | 7.5 | 56.1 | 94.2 | 23.2 | 2.7 | 0.6 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 289
  bar [274.9, 43.5, 270.4, 201.2, 93, 18.8, 36.1, 5.7]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 60.6 | 10.8 | 58.3 | 42.0 | 21.2 | 5.9 | 11.8 | 1.0 |
| `dotnet build` (web) | 159.8 | 25.8 | 158.3 | 140.1 | 60.7 | 9.5 | 17.9 | 3.0 |
| `dotnet run` to the first response | 54.5 | 6.9 | 53.8 | 19.1 | 11.1 | 3.4 | 6.4 | 1.7 |
| a later request | 0.126 | 0.025 | 0.101 | 0.223 | 0.046 | 0.010 | 0.038 | 0.005 |

</details>

### Where cs-linux stands

- **Rulidot is still ahead with every engine**: with the JIT, the .NET SDK rows take Rulidot 22.2 s against
  cs-linux's 63.0 s on x64 (2.8×) and 15.8 s against 31.2 s on arm64 (2.0×); the ASP.NET Core rows 28.1 against
  62.7 s (2.2×) and 18.8 against 43.5 s (2.3×); the shell rows 2.49 against 3.62 s (1.5×) and 1.73 against 2.68 s
  (1.5×). Rulidot's boot is 0.04 to 0.05 s shorter. Rulidot's interpreter takes about a third of kwemu's time on
  the SDK rows.
- Against go-linux: cs-linux's JIT is 1.5 times as fast on the arm64 shell rows and 11 times on the SDK rows;
  the interpreters (both kwemu) are within a few percent of each other.
- Closing the gap with Rulidot: [#224](https://github.com/guitarrapc/cs-linux/issues/224).

## 2026-12-18

### macOS, Apple M4 (Mac mini, 10 cores)

All eight engines on one machine: the only host where every tool has a hypervisor. cs-linux 1467309, go-linux
4ea7def (with the JIT patch), Rulidot 10e78be (`rulic`, Native AOT, signed with the hypervisor entitlement);
host .NET SDK 11.0.101. The Rulidot columns were measured in a second run on the same machine, right after the
first.

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "cs-linux hypervisor", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 24
  bar [20.17, 1.68, 0.67, 23.25, 4.47, 12.24, 1.14, 0.62, 0.35]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | cs-linux hypervisor | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.07 | 0.07 | 0.06 | 0.92 | 0.93 | 0.05 | 0.05 | 0.05 | 0.00 |
| shell loop, 100,000 iterations | 7.20 | 0.50 | 0.14 | 7.91 | 1.47 | 4.48 | 0.29 | 0.13 | 0.21 |
| `dd 32M \| sha256sum` | 2.45 | 0.25 | 0.17 | 3.46 | 1.18 | 2.52 | 0.17 | 0.15 | 0.02 |
| `seq 1000000 \| gzip \| gunzip` | 10.52 | 0.93 | 0.36 | 11.88 | 1.82 | 5.24 | 0.68 | 0.34 | 0.12 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "cs-linux hypervisor", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 146
  bar [138.8, 15.8, 4.3, 136.6, 89.6, 66.4, 9.6, 3.9, 2.2]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | cs-linux hypervisor | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.3 | 0.1 | 0.0 | 0.3 | 0.2 | 0.2 | 0.1 | 0.0 | 0.0 |
| `dotnet new console` | 29.9 | 5.8 | 2.4 | 29.6 | 19.5 | 17.0 | 3.5 | 1.7 | 0.6 |
| `dotnet build` | 68.3 | 6.1 | 1.2 | 67.6 | 35.0 | 30.4 | 4.3 | 1.7 | 0.6 |
| `dotnet run` | 40.6 | 3.9 | 0.7 | 39.4 | 35.1 | 19.0 | 1.8 | 0.5 | 1.0 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "cs-linux hypervisor", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 197
  bar [187.2, 19.4, 4.4, 186, 77.2, 81.7, 10.4, 3.7, 19.6, 1.6]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | cs-linux hypervisor | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 32.1 | 6.4 | 2.1 | 32.0 | 20.1 | 17.6 | 3.8 | 2.2 | 6.1 | 0.3 |
| `dotnet build` (web) | 113.7 | 8.4 | 1.7 | 115.4 | 46.8 | 44.4 | 5.4 | 1.4 | 9.9 | 0.7 |
| `dotnet run` to the first response | 41.4 | 4.6 | 0.6 | 38.6 | 10.3 | 19.7 | 1.2 | 0.1 | 3.6 | 0.6 |
| a later request | 0.046 | 0.025 | 0.009 | 0.054 | 0.111 | 0.041 | 0.011 | 0.010 | 0.058 | 0.008 |

</details>

- With the hypervisor, cs-linux and Rulidot are close to each other and to the host: the .NET SDK rows total
  4.3 s and 3.9 s against the host's 2.2 s (cs-linux is ahead on `dotnet build`, 1.2 against 1.7 s).
- With the JIT, Rulidot takes 1.4 to 3.8 times less than cs-linux (SDK rows 9.6 against 15.8 s); cs-linux's JIT
  takes 2.0 to 9.0 times less than go-linux's (89.6 s), which still interprets FP, vector arithmetic and atomics.
- Rulidot's own interpreter takes about half the time of kwemu (cs-linux's and go-linux's) on the SDK rows, and
  about the same on `sha256sum`.
- "host" runs macOS's own shell and tools, so its shell rows are not BusyBox's.

### GitHub's linux-x64 runner (AMD EPYC 7763, 4 cores)

cs-linux 06d7ff1, go-linux 4ea7def, Rulidot 10e78be (`rulic`, Native AOT), [bench run 50352406397](https://github.com/guitarrapc/cs-linux/actions/runs/50352406397).
go-linux has no JIT on x64 and cs-linux's hypervisor is macOS-only; Rulidot's hypervisor here is KVM.

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 61
  bar [58.55, 5.34, 57.14, 28.39, 3.65, 3.16, 0.43]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.21 | 0.22 | 0.41 | 0.08 | 0.07 | 0.11 | 0.01 |
| shell loop, 100,000 iterations | 16.72 | 1.69 | 16.22 | 8.55 | 0.95 | 0.79 | 0.13 |
| `dd 32M \| sha256sum` | 6.60 | 0.69 | 7.15 | 5.83 | 0.71 | 0.82 | 0.04 |
| `seq 1000000 \| gzip \| gunzip` | 35.23 | 2.96 | 33.77 | 14.01 | 1.99 | 1.55 | 0.26 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 500
  bar [476.5, 71.2, 452.2, 163, 27.9, 22.4, 9.1]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.7 | 0.5 | 0.6 | 0.4 | 0.1 | 0.2 | 0.0 |
| `dotnet new console` | 123.5 | 17.6 | 111.0 | 47.6 | 9.2 | 7.4 | 6.1 |
| `dotnet build` | 245.9 | 34.2 | 218.9 | 67.6 | 11.5 | 10.5 | 1.9 |
| `dotnet run` | 107.1 | 19.4 | 122.3 | 47.8 | 7.2 | 4.5 | 1.1 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 578
  bar [550.6, 92.2, 388.8, 206.8, 33, 29.5, 84.3, 8.4]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 80.2 | 20.3 | 74.4 | 49.9 | 9.8 | 8.7 | 24.6 | 1.5 |
| `dotnet build` (web) | 352.9 | 53.4 | 262.1 | 114.1 | 15.2 | 14.0 | 41.2 | 4.6 |
| `dotnet run` to the first response | 117.5 | 18.5 | 52.3 | 42.8 | 8.0 | 6.8 | 18.5 | 2.3 |
| a later request | 0.030 | 0.063 | 0.025 | 0.207 | 0.023 | 0.024 | 0.098 | 0.011 |

</details>


### GitHub's linux-arm64 runner (4 cores)

The same versions and run. No hypervisor column: the runner has no KVM, and Rulidot's KVM support is x64 only.

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 41
  bar [36.38, 3.84, 39.28, 6.07, 21.21, 2.42, 0.38]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.16 | 0.17 | 0.33 | 0.81 | 0.09 | 0.09 | 0.00 |
| shell loop, 100,000 iterations | 8.31 | 1.19 | 9.11 | 2.00 | 4.56 | 0.70 | 0.12 |
| `dd 32M \| sha256sum` | 5.84 | 0.54 | 6.58 | 1.21 | 5.10 | 0.29 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 22.23 | 2.11 | 23.59 | 2.86 | 11.55 | 1.43 | 0.23 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 390
  bar [339.7, 97.9, 362.7, 371.6, 121.3, 35.3, 9]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | host |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.5 | 0.3 | 0.6 | 0.8 | 0.3 | 0.1 | 0.0 |
| `dotnet new console` | 87.4 | 20.4 | 91.5 | 69.3 | 28.1 | 11.4 | 5.7 |
| `dotnet build` | 174.7 | 50.6 | 187.3 | 223.6 | 55.1 | 17.1 | 2.0 |
| `dotnet run` | 77.6 | 26.9 | 83.9 | 78.7 | 38.1 | 6.8 | 1.3 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 508
  bar [403.8, 120.6, 483.8, 463.2, 142.8, 38.8, 77.3, 7.5]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 92.9 | 20.6 | 97.7 | 65.7 | 28.6 | 10.7 | 24.1 | 1.6 |
| `dotnet build` (web) | 230.8 | 74.1 | 266.1 | 326.3 | 81.3 | 20.6 | 38.8 | 4.2 |
| `dotnet run` to the first response | 80.1 | 25.9 | 120.0 | 71.2 | 32.9 | 7.5 | 14.4 | 1.7 |
| a later request | 0.032 | 0.180 | 0.032 | 0.247 | 0.149 | 0.034 | 0.049 | 0.007 |

</details>


### Where cs-linux stood then

- **Against Rulidot, cs-linux is behind with every engine.** On the .NET SDK rows (new console + build + run),
  Rulidot's JIT takes 27.9 s on x64 against cs-linux's 71.2 s (2.6×), 35.3 s on arm64 against 97.9 s (2.8×),
  and 9.6 s on the M4 against 15.8 s (1.6×). With the hypervisor on the M4 the two are close (3.9 s against
  4.3 s). Rulidot's `rulic` also starts faster (0.05 to 0.09 s against 0.07 to 0.22 s).
- **Against go-linux, cs-linux's JIT is 1.4 to 9 times as fast** where go-linux has a JIT (arm64 and macOS). go-linux's
  JIT is slower than its own interpreter on `dotnet build` on the arm64 runner (223.6 against 187.3 s).
- **The interpreters**: cs-linux's and go-linux's are both kwemu and mostly within about 10% of each other
  (go-linux's was faster on the x64 ASP.NET Core build and run); Rulidot's own interpreter takes a third to a
  half of their time on the SDK rows.
- `--cpus 4` helps the ASP.NET Core build (Roslyn compiles on several threads) on the runners, but not on the M4,
  where the single-CPU JIT is already fast.

## Earlier results

Older measurements, kept as they were written (column names of their time: "cs-linux" was the interpreter,
"go-linux BasicBlockJIT" the JIT; Rulidot ran its `Rulidot.Cli` in its own Alpine image).

<details><summary>Earlier results, 2026-12-15 to 2026-12-17</summary>

### 2026-12-17, GitHub's runners, with go-linux's BasicBlockJIT

- cs-linux 082b10f / 0b6f806 (NativeAOT; the same engine, the second only changes the bench)
- go-linux 3d98a3e (with #26, BasicBlockJIT: FP, exclusives, superblocks)
- Rulidot 25011cd (`Rulidot.Cli`, Release, its default engine)

Bench runs [50075643770](https://github.com/guitarrapc/cs-linux/actions/runs/50075643770) (SDK and
ASP.NET Core rows) and [50086327528](https://github.com/guitarrapc/cs-linux/actions/runs/50086327528)
(the rows below, with Rulidot). Rulidot's command line does not run OCI images, so it has no SDK rows.

linux-arm64, 4 cores:

| | cs-linux | cs-linux --jit=block | go-linux | go-linux BasicBlockJIT | Rulidot | host |
| --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.17 | 0.17 | 0.32 | 0.79 | 1.32 | 0.00 |
| shell loop, 100,000 iterations | 8.10 | 1.20 | 9.06 | 1.86 | 1.93 | 0.12 |
| `dd 32M \| sha256sum` | 5.59 | 0.54 | 6.52 | 1.06 | 1.55 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 21.18 | 2.09 | 23.51 | 2.67 | 2.74 | 0.23 |

| | cs-linux | cs-linux --jit=block | go-linux | go-linux BasicBlockJIT | host |
| --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.5 | 0.3 | 0.6 | 0.8 | 0.0 |
| `dotnet new console` | 83.7 | 19.6 | 88.0 | 68.5 | 4.4 |
| `dotnet build` | 170.6 | 46.5 | 183.1 | 227.0 | 2.0 |
| `dotnet run` | 78.4 | 23.6 | 145.7 | 173.9 | 1.3 |

| | cs-linux | cs-linux --jit=block | cs-linux --jit=block --cpus 4 | go-linux | go-linux BasicBlockJIT | host |
| --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 92.3 | 20.7 | 24.8 | 95.4 | 68.0 | 1.7 |
| `dotnet build` (web) | 243.4 | 70.3 | 40.7 | 251.0 | 364.0 | 4.1 |
| `dotnet run` to the first response | 79.3 | 25.6 | 15.0 | 87.3 | 103.9 | 1.7 |
| a later request | 0.036 | 0.162 | 0.094 | 0.025 | 0.152 | 0.009 |

linux-x64, 4 cores (AMD EPYC 7763); go-linux has no JIT on x64:

| | cs-linux | cs-linux --jit=block | go-linux | Rulidot | host |
| --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.26 | 0.23 | 1.02 | 1.44 | 0.00 |
| shell loop, 100,000 iterations | 16.18 | 1.59 | 16.68 | 2.27 | 0.13 |
| `dd 32M \| sha256sum` | 6.36 | 0.69 | 6.68 * | 2.01 | 0.04 |
| `seq 1000000 \| gzip \| gunzip` | 32.57 | 2.82 | 34.07 | 3.42 | 0.25 |

| | cs-linux | cs-linux --jit=block | go-linux | host |
| --- | --- | --- | --- | --- |
| `dotnet --version` | 0.7 | 0.5 | 0.6 | 0.0 |
| `dotnet new console` | 75.4 | 21.8 | 114.5 | 5.6 |
| `dotnet build` | 246.7 | 40.7 | 227.0 | 1.9 |
| `dotnet run` | 109.9 | 25.1 | 121.5 | 1.5 |

| | cs-linux | cs-linux --jit=block | cs-linux --jit=block --cpus 4 | go-linux | host |
| --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 79.1 | 22.3 | 28.5 | 123.0 | 1.6 |
| `dotnet build` (web) | 298.4 | 61.6 | 50.7 | 314.8 | 4.6 |
| `dotnet run` to the first response | 55.6 | 25.4 | 23.7 | 111.8 | 2.9 |
| a later request | 0.045 | 0.222 | 0.094 | 0.052 | 0.012 |

\* From run 50075643770: in 50086327528 the registry answered go-linux's requests with 429 Too Many
Requests on that row (go-linux asks the registry on every run). The script now keeps the fastest run
that did not fail.

- go-linux's BasicBlockJIT is 4.9 to 8.8 times as fast as its interpreter on the short workloads, and
  cs-linux's `--jit=block` 6.7 to 10.4 times as fast as its own; cs-linux's block JIT took 1.3 to 2.0
  times less than go-linux's (shell loop 1.20 against 1.86 s, `sha256sum` 0.54 against 1.06 s).
- On the .NET SDK, go-linux's BasicBlockJIT helps `dotnet new` (88.0 to 68.5 s) but makes `build` and
  `run` slower than its interpreter (183.1 to 227.0 s, 145.7 to 173.9 s). Its README says it still
  interprets floating point, vector arithmetic and atomics, which the .NET runtime and Roslyn use a lot.
  cs-linux's `--jit=block` took 3.5 times less on `new`, 4.9 times less on `build` and 7.4 times less on
  `run` than go-linux's BasicBlockJIT; on the ASP.NET Core rows, 3.3 to 5.2 times less (with
  `--cpus 4`, 2.7 to 8.9 times).
- Against Rulidot, cs-linux's `--jit=block` is faster as whole commands, on both runners. Most of that is
  Rulidot's start (1.3 to 1.4 s for `true`, against 0.2 s): less the boot row, Rulidot's workloads took
  1.3 to 1.7 times less than cs-linux's on arm64 (shell loop 0.61 against 1.03 s) and on x64 (0.83
  against 1.36 s), except `sha256sum` on x64 (0.57 against 0.46 s).

### 2026-12-16, ASP.NET Core (`dotnet new web`), 4 cores (Intel Xeon @ 2.3 GHz, a cloud container)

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

### 2026-12-15 (night), Rulidot's SDK script on both, one machine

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

### 2026-12-15 (later), GitHub's runners: linux-x64 and linux-arm64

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

### 2026-12-15, 4 cores (Intel Xeon @ 2.3 GHz, a cloud container)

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

</details>
