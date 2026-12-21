# Speed: cs-linux, go-linux, Rulidot and kakuji

The same guest workloads on each tool and each of its engines, side by side. This page holds only the latest
measurement; earlier ones are in the git history of this file. Charts show the total of a table's workloads
(lower is better); each table is in the collapsed "Table" under its chart.

## Conditions

| | |
| --- | --- |
| Run | [bench run 50646974418](https://github.com/guitarrapc/cs-linux/actions/runs/50646974418), 2026-12-20 (`gh workflow run bench.yml -f dotnet=true`) |
| Hosts | GitHub's `ubuntu-latest` (linux-x64, AMD EPYC 9V74 this run) and `ubuntu-24.04-arm` (linux-arm64), 4 cores each |
| Versions | cs-linux 20a5de8 (main after v0.1.0), go-linux 063ee59, Rulidot 55ef135, kakuji v0.1.0 |
| Builds | cs-linux and Rulidot (`rulic`) are Native AOT; go-linux is `go build ./cmd/golinux` with [golinux-jit.patch](../../scripts/bench/golinux-jit.patch) on arm64 (its CLI has no JIT flag); kakuji is its latest release binary |
| Images | `public.ecr.aws/docker/library/alpine:3.22` (512 MiB of guest memory) for the shell rows; `mcr.microsoft.com/dotnet/sdk:11.0` (2 GiB) for the .NET SDK and ASP.NET Core rows |
| Host column | the same command on the runner itself, with its own tools and .NET SDK 11.0 |
| Timing | wall clock of the whole command (boot, workload, stop). Shell rows: the fastest of 3 runs, the columns taking turns. SDK rows: one run, each step timed inside the guest. ASP.NET Core: `dotnet run` until the first answer on a published port, then one more request |
| Warm-up | one `true` per column first (image pulled and converted, kernels compiled, caches filled) |

Engines, one column each:

| | interpreter | JIT | hypervisor |
| --- | --- | --- | --- |
| cs-linux | `--jit=none` (kwemu) | `--jit=block` (the CLI's default) | `--hypervisor`: Hypervisor.framework on macOS, KVM on Linux arm64 (no `/dev/kvm` on GitHub's runners) |
| go-linux | its CLI (kwemu) | BasicBlockJIT, `GOLINUX_JIT=block` with the patch; arm64 only | none |
| Rulidot | `RULIDOT_CPU_BACKEND=none` | its default engine | `RULIDOT_HYPERVISOR=required` (KVM on the x64 runner) |
| kakuji | `kakuji run` (its only engine) | none | none |

Compare columns within one run only: the x64 runner's CPU changes from run to run, and the SDK rows of cs-linux
vary by up to 2x when MSBuild's build server does or does not survive `dotnet new` (set
`DOTNET_CLI_USE_MSBUILD_SERVER=0` to see one case).

## Reproduce

On GitHub (the [bench workflow](../../.github/workflows/bench.yml); weekly without the SDK rows):

```sh
gh workflow run bench.yml -R guitarrapc/cs-linux -f dotnet=true   # about 70 minutes
```

By hand on a Linux host, from this repository (`RID` is `linux-x64` or `linux-arm64`):

```sh
RID=linux-x64 T=$(mktemp -d)
dotnet publish src/CsLinux.Cli -c Release -r $RID -o out-aot

git clone https://github.com/goccy/go-linux $T/go-linux && git -C $T/go-linux checkout 063ee59
git -C $T/go-linux apply "$PWD/scripts/bench/golinux-jit.patch"      # arm64 only; then GOLINUX_JIT=1
(cd $T/go-linux && go build -o $T/golinux ./cmd/golinux)

git clone https://github.com/mayuki/Rulidot $T/Rulidot && git -C $T/Rulidot checkout 55ef135
dotnet publish $T/Rulidot/src/Rulidot.Containers.Cli -c Release -r $RID -p:RulidotAot=true -o $T/rulic

curl -fsSLo $T/kakuji.zip https://github.com/nwtgck/kakuji/releases/download/v0.1.0/kakuji-linux-x86_64.zip   # or -arm64
unzip -q $T/kakuji.zip -d $T/kakuji

CSLINUX=out-aot/cslinux GOLINUX=$T/golinux RULIDOT=$T/rulic/rulic RULIDOT_HV=1 \
  KAKUJI=$(find $T/kakuji -type f -name kakuji) \
  scripts/bench/compare.sh -n 3 --dotnet | python3 scripts/bench/charts.py
GOLINUX_SRC=$T/go-linux scripts/bench/embed.sh -n 5
```

`RULIDOT_HV=1` needs a writable `/dev/kvm`. On macOS add `CSLINUX_HV=1` (the `cslinux` executable signed with
`src/CsLinux.Cli/hypervisor.entitlements`) and `GOLINUX_JIT=1`.

## Where cs-linux stands

- **Rulidot's JIT is ahead**: the .NET SDK rows take it 24.5 s against cs-linux's 66.8 s on x64 (2.7x) and 31.1
  against 77.2 s on arm64 (2.5x); ASP.NET Core 29.9 against 65.2 s (2.2x) and 34.9 against 117.5 s (3.4x); the
  shell rows are closer, 1.25x and 1.36x. Work on the gap: [#224](https://github.com/guitarrapc/cs-linux/issues/224).
- **Against go-linux** (arm64, its JIT): cs-linux's JIT takes 1.9x less on the shell rows and 4.0x less on the SDK
  rows.
- **Interpreters**: Rulidot's own is about 2.2x as fast as kwemu (cs-linux's and go-linux's) on the shell rows;
  kakuji's is about even with kwemu.

## linux-x64

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 40
  bar [35.74, 3.3, 36.69, 15.97, 2.63, 2.04, 38.4, 0.32]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.06 | 0.07 | 0.34 | 0.10 | 0.08 | 0.12 | 0.37 | 0.00 |
| shell loop, 100,000 iterations | 10.94 | 0.91 | 11.39 | 5.14 | 0.70 | 0.50 | 11.61 | 0.10 |
| `dd 32M \| sha256sum` | 5.22 | 0.44 | 5.62 | 2.59 | 0.46 | 0.44 | 7.02 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 19.58 | 1.95 | 19.68 | 8.24 | 1.47 | 1.10 | 19.77 | 0.19 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 357
  bar [339.7, 66.8, 328.2, 106.3, 24.5, 20, 11.1]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.5 | 0.3 | 0.5 | 0.3 | 0.1 | 0.1 | 0.9 | 0.0 |
| `dotnet new console` | 86.1 | 16.3 | 84.3 | 24.8 | 8.1 | 6.6 | dotnet FAIL | 8.5 |
| `dotnet build` | 180.9 | 28.8 | 166.7 | 50.5 | 10.3 | 9.7 | FAIL | 1.6 |
| `dotnet run` | 72.7 | 21.7 | 77.2 | 31.0 | 6.1 | 3.7 | FAIL | 1.0 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 437
  bar [416.4, 65.2, 406.5, 130.3, 29.9, 24.2, 71.8, 8.8]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 91.9 | 17.4 | 93.5 | 26.3 | 8.6 | 6.9 | FAIL | 20.5 | 1.4 |
| `dotnet build` (web) | 238.2 | 39.3 | 232.7 | 71.7 | 13.9 | 12.6 | FAIL | 34.7 | 4.6 |
| `dotnet run` to the first response | 86.3 | 8.5 | 80.3 | 32.3 | 7.4 | 4.7 | FAIL | 16.6 | 2.8 |
| a later request | 0.032 | 0.066 | 0.043 | 0.081 | 0.034 | 0.018 | FAIL | 0.234 | 0.011 |

</details>

## linux-arm64

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 41
  bar [34.75, 3.19, 39.39, 5.93, 17.13, 2.35, 33.22, 0.38]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.05 | 0.06 | 0.34 | 0.76 | 0.06 | 0.06 | 0.32 | 0.00 |
| shell loop, 100,000 iterations | 7.92 | 0.96 | 9.16 | 1.97 | 3.96 | 0.67 | 8.41 | 0.12 |
| `dd 32M \| sha256sum` | 5.36 | 0.38 | 6.61 | 1.19 | 3.01 | 0.27 | 6.49 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 21.47 | 1.85 | 23.62 | 2.77 | 10.16 | 1.41 | 18.32 | 0.23 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 365
  bar [301.3, 77.2, 347.5, 308.8, 103.6, 31.1, 15.5]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.5 | 0.2 | 0.6 | 0.7 | 0.3 | 0.1 | 0.8 | 0.0 |
| `dotnet new console` | 77.9 | 17.8 | 85.7 | 61.4 | 23.7 | 10.5 | dotnet FAIL | 12.6 |
| `dotnet build` | 151.7 | 33.1 | 161.5 | 174.1 | 49.3 | 14.3 | FAIL | 1.8 |
| `dotnet run` | 71.7 | 26.3 | 100.3 | 73.3 | 30.6 | 6.3 | FAIL | 1.1 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 628
  bar [342.8, 117.5, 462.9, 598, 126.3, 34.9, 70.9, 10.2]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 54.1 | 20.0 | 94.7 | 67.9 | 25.1 | 10.0 | FAIL | 21.7 | 1.6 |
| `dotnet build` (web) | 214.8 | 71.3 | 254.2 | 358.9 | 71.8 | 17.9 | FAIL | 35.6 | 5.8 |
| `dotnet run` to the first response | 73.9 | 26.2 | 114.0 | 171.2 | 29.4 | 7.0 | FAIL | 13.6 | 2.8 |
| a later request | 0.054 | 0.113 | 0.044 | 0.263 | 0.118 | 0.017 | FAIL | 0.064 | 0.007 |

</details>

## Time to the first result, embedded

A program that embeds the library starts one machine of the base system, waits for its first command's output
(`uname -m`), then runs a second command: one machine per process, as a function's cold start
([scripts/bench/embed.sh](../../scripts/bench/embed.sh), same run, medians of 5 processes, ms). "in program"
counts from `main`, "whole process" includes the runtime's start. cs-linux starts from a boot template by
default ([docs/speed.md](../speed.md#time-to-the-first-result)); "boots" is `CSLINUX_TEMPLATE=0`.

```mermaid
xychart-beta horizontal
  title "New machine to its first result, whole process, NativeAOT from a template vs go-linux (ms)"
  x-axis ["cs-linux x64", "go-linux x64", "cs-linux arm64", "go-linux arm64"]
  y-axis "milliseconds" 0 --> 80
  bar [40, 72, 38, 72]
```

<details><summary>Tables (milliseconds)</summary>

linux-x64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 29.3 | 40 | 1.6 |
| cs-linux NativeAOT | boots | 111.3 | 125 | 1.2 |
| cs-linux JIT | from a template | 52.3 | 94 | 5.4 |
| cs-linux JIT | boots | 328.0 | 370 | 5.3 |
| go-linux | boots | 60.5 | 72 | 1.3 |

linux-arm64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 27.6 | 38 | 2.2 |
| cs-linux NativeAOT | boots | 95.5 | 104 | 1.2 |
| cs-linux JIT | from a template | 50.6 | 80 | 3.8 |
| cs-linux JIT | boots | 233.1 | 265 | 4.1 |
| go-linux | boots | 63.0 | 72 | 1.2 |

</details>

## macOS, Apple M4 (all three hypervisors)

The only host where cs-linux's `--hypervisor` runs, so measured separately: 2026-12-18 on a Mac mini (M4,
10 cores), cs-linux 1467309, go-linux 4ea7def (with the JIT patch), Rulidot 10e78be (`rulic`, Native AOT, signed
with the hypervisor entitlement), host .NET SDK 11.0.101. Same script, with `CSLINUX_HV=1 RULIDOT_HV=1
GOLINUX_JIT=1`. "host" runs macOS's own shell and tools, not BusyBox.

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

With the hypervisor cs-linux and Rulidot are close to each other and to the host (SDK rows 4.3 s and 3.9 s
against 2.2 s).

## Linux arm64, KVM nested on an Apple M4 (reference only)

No bare-metal arm64 host with `/dev/kvm` was available, so cs-linux's KVM path was measured in a Linux VM
with nested virtualization (Lima, `vz`, Ubuntu 24.04, kernel 6.8, 4 CPUs, 8 GiB, THP `madvise`) on the Mac
mini above, 2026-12-21, at cs-linux 6cfaefa (LinuxWasm2Cs 0.21.2, 1 ms slices); medians of 2-3 runs. Under nested
virtualization every exit to the host costs tens of microseconds, so these numbers say little about KVM on
bare metal. The interpreter's shell row is from an earlier build (dab6929) in the same VM.

```mermaid
xychart-beta horizontal
  title "Nested KVM: dotnet new console + build + run (s, lower is better)"
  x-axis ["cs-linux JIT", "cs-linux hypervisor"]
  y-axis "seconds" 0 --> 25
  bar [18.5, 22.6]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | cs-linux hypervisor |
| --- | --- | --- | --- |
| boot (`true`) | ― | ― | 0.72 |
| shell loop + sha256sum + gzip | 20.7 | ― | 3.72 |
| `dotnet new console` | ― | 6.3 | 7.7 |
| `dotnet build` | ― | 7.2 | 9.0 |
| `dotnet run` | ― | 5.0 | 5.9 |

</details>

## Size

linux-x64, one executable each with the kernel inside (cs-linux's and Rulidot's each carry two kernels, UP and
SMP). cs-linux measured 2026-12-20 from its v0.1.0 release; the others 2026-12-19.

| | executable | gzip -9 | installed as a .NET tool |
| --- | ---: | ---: | ---: |
| cs-linux v0.1.0 (release, Native AOT) | 51.7 MB | 27.3 MB | 108 MB |
| go-linux 063ee59 (`go build ./cmd/golinux`; stripped 61.2 MB) | 91.4 MB | 25.5 MB | ― |
| Rulidot `rulic` 0.2.0 (NuGet, Native AOT) | 54.9 MB | 25.8 MB | 108 MB |
| kakuji v0.1.0 (release) | 35.5 MB | 15.8 MB | ― |

"Installed as a .NET tool" is the whole `dotnet tool install --tool-path` directory: the executable plus about
twice the compressed package, since the tool store keeps two copies of
the `.nupkg`.
