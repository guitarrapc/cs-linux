# Speed: cs-linux, go-linux, Rulidot and kakuji

The same guest workloads on each tool and each of its engines, side by side. This page holds only the latest
measurement; earlier ones are in the git history of this file. Charts show the total of a table's workloads
(lower is better); each table is in the collapsed "Table" under its chart.

## Conditions

| | |
| --- | --- |
| Run | [bench run 50879854302](https://github.com/guitarrapc/cs-linux/actions/runs/50879854302), 2026-12-21 (`gh workflow run bench.yml -f dotnet=true -f node=true`) |
| Hosts | GitHub's `ubuntu-latest` (linux-x64, AMD EPYC 9V45 this run) and `ubuntu-24.04-arm` (linux-arm64), 4 cores each |
| Versions | cs-linux bd20548 (main), go-linux 9e9fbe8, Rulidot 186eef8 (v0.2.0 + 36, the wasm64 kernel), kakuji v0.2.0 |
| Builds | cs-linux and Rulidot (`rulic`) are Native AOT; go-linux is `go build ./cmd/golinux` with [golinux-jit.patch](../../scripts/bench/golinux-jit.patch) on arm64 (its CLI has no JIT flag); kakuji is its latest release binary |
| Images | `public.ecr.aws/docker/library/alpine:3.22` (512 MiB of guest memory) for the shell rows; `public.ecr.aws/docker/library/node:22-alpine` (1 GiB) for the JavaScript rows; `public.ecr.aws/docker/library/python:3.14-slim` (512 MiB) for the CPython and OpenSSL rows, which are not in this run yet; `mcr.microsoft.com/dotnet/sdk:11.0` (2 GiB) for the .NET SDK and ASP.NET Core rows |
| Host column | the same command on the runner itself, with its own tools and .NET SDK 11.0 |
| Timing | wall clock of the whole command (boot, workload, stop). Shell rows: the fastest of 3 runs, the columns taking turns. SDK rows: one run, each step timed inside the guest. ASP.NET Core: `dotnet run` until the first answer on a published port, then one more request |
| Warm-up | one `true` per column first (image pulled and converted, kernels compiled, caches filled) |

Engines, one column each:

| | interpreter | JIT | hypervisor |
| --- | --- | --- | --- |
| cs-linux | `--jit=none` (kwemu in this run; since #355 the command runs its own interpreter there, and `CSLINUX_INTERP=kwemu` gives kwemu) | `--jit=block` (the CLI's default) | `--hypervisor`: Hypervisor.framework on macOS, KVM on Linux arm64 (no `/dev/kvm` on GitHub's runners) |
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

- **Rulidot's JIT is ahead**: the .NET SDK rows take it 19.6 s against cs-linux's 38.7 s on x64 (2.0x) and 39.2
  against 97.9 s on arm64 (2.5x); ASP.NET Core 21.1 against 46.5 s (2.2x) and 38.5 against 89.9 s (2.3x); the
  shell rows are closer, 1.31x and 1.36x, and JavaScript 1.57x and 1.40x. Work on the gap:
  [#224](https://github.com/guitarrapc/cs-linux/issues/224).
- **Against go-linux** (arm64, its JIT): cs-linux's JIT takes 1.9x less on the shell rows, 5.6x less on JavaScript
  and 3.8x less on the SDK rows.
- **Interpreters**: Rulidot's own is about 2x as fast as kwemu (cs-linux's and go-linux's) on the shell rows;
  kakuji's is level with kwemu on arm64 (ahead on gzip, [#264](https://github.com/guitarrapc/cs-linux/issues/264))
  and 12% behind on x64.

## linux-x64

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 32
  bar [27.11, 2.6, 27.89, 13.54, 1.98, 1.47, 30.39, 0.23]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.05 | 0.06 | 0.32 | 0.07 | 0.08 | 0.10 | 0.33 | 0.00 |
| shell loop, 100,000 iterations | 9.57 | 0.74 | 9.81 | 6.53 | 0.54 | 0.39 | 10.56 | 0.06 |
| `dd 32M \| sha256sum` | 3.75 | 0.31 | 4.00 | 1.60 | 0.32 | 0.31 | 4.34 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 13.79 | 1.55 | 14.08 | 5.41 | 1.12 | 0.77 | 15.49 | 0.14 |

</details>

```mermaid
xychart-beta horizontal
  title "JavaScript (node): start + loop + JSON (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 17
  bar [10.98, 2.39, 11.7, 5.81, 1.52, 1.45, 15.78, 0.25]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `node -e 0` | 0.40 | 0.28 | 0.68 | 0.32 | 0.20 | 0.23 | 1.08 | 0.02 |
| node loop, 3e7 iterations | 1.84 | 0.50 | 2.13 | 0.92 | 0.37 | 0.40 | 2.79 | 0.07 |
| node: 300k objects to JSON and back, sorted | 8.74 | 1.61 | 8.89 | 4.57 | 0.95 | 0.82 | 11.91 | 0.16 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "host"]
  y-axis "seconds" 0 --> 259
  bar [246.6, 38.7, 225.6, 102.4, 19.6, 15.4, 10.5]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.4 | 0.2 | 0.4 | 0.2 | 0.1 | 0.1 | 0.7 | 0.0 |
| `dotnet new console` | 45.7 | 11.8 | 45.6 | 25.1 | 6.8 | 5.5 | dotnet FAIL | 7.4 |
| `dotnet build` | 140.2 | 17.7 | 123.3 | 48.6 | 9.6 | 7.3 | FAIL | 2.3 |
| `dotnet run` | 60.7 | 9.2 | 56.7 | 28.7 | 3.2 | 2.6 | FAIL | 0.8 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "Rulidot interpreter", "Rulidot JIT", "Rulidot hypervisor", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 333
  bar [316.9, 46.5, 312.2, 127.4, 21.1, 16.6, 53.5, 8.4]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | Rulidot interpreter | Rulidot JIT | Rulidot hypervisor | kakuji interpreter | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 49.0 | 13.4 | 48.8 | 27.2 | 6.5 | 5.0 | FAIL | 15.1 | 1.0 |
| `dotnet build` (web) | 201.3 | 26.9 | 195.5 | 72.2 | 11.1 | 9.2 | FAIL | 28.8 | 5.1 |
| `dotnet run` to the first response | 66.6 | 6.2 | 67.9 | 28.0 | 3.5 | 2.4 | FAIL | 9.6 | 2.3 |
| a later request | 0.022 | 0.056 | 0.034 | 0.049 | 0.021 | 0.018 | FAIL | 0.568 | 0.009 |

</details>

## linux-arm64

```mermaid
xychart-beta horizontal
  title "Shell workloads: loop + sha256sum + gzip (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 40
  bar [34.56, 3.23, 38.51, 6.12, 16.66, 2.38, 34.56, 0.38]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| boot (`true`) | 0.06 | 0.06 | 0.32 | 0.87 | 0.08 | 0.08 | 0.37 | 0.00 |
| shell loop, 100,000 iterations | 7.91 | 0.99 | 8.97 | 2.06 | 4.03 | 0.68 | 9.02 | 0.12 |
| `dd 32M \| sha256sum` | 5.36 | 0.36 | 6.23 | 1.23 | 3.05 | 0.28 | 6.44 | 0.03 |
| `seq 1000000 \| gzip \| gunzip` | 21.29 | 1.88 | 23.31 | 2.83 | 9.58 | 1.42 | 19.10 | 0.23 |

</details>

```mermaid
xychart-beta horizontal
  title "JavaScript (node): start + loop + JSON (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "kakuji interpreter", "host"]
  y-axis "seconds" 0 --> 21
  bar [15.97, 3.07, 18.59, 17.15, 9.11, 2.2, 19.9, 0.41]
```

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `node -e 0` | 0.59 | 0.35 | 1.00 | 2.09 | 0.42 | 0.28 | 1.25 | 0.02 |
| node loop, 3e7 iterations | 2.81 | 0.59 | 3.57 | 3.03 | 1.81 | 0.51 | 4.21 | 0.10 |
| node: 300k objects to JSON and back, sorted | 12.57 | 2.13 | 14.02 | 12.03 | 6.88 | 1.41 | 14.44 | 0.29 |

</details>

```mermaid
xychart-beta horizontal
  title ".NET SDK: new console + build + run (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "host"]
  y-axis "seconds" 0 --> 391
  bar [289.3, 97.9, 355, 372.6, 105.3, 39.2, 10.5]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet --version` | 0.5 | 0.2 | 0.6 | 0.8 | 0.3 | 0.1 | 0.8 | 0.0 |
| `dotnet new console` | 56.1 | 22.5 | 89.4 | 69.2 | 24.5 | 11.2 | dotnet FAIL | 6.9 |
| `dotnet build` | 156.9 | 49.8 | 179.4 | 225.3 | 49.6 | 17.4 | FAIL | 2.3 |
| `dotnet run` | 76.3 | 25.6 | 86.2 | 78.1 | 31.2 | 10.6 | FAIL | 1.3 |

</details>

```mermaid
xychart-beta horizontal
  title "ASP.NET Core: new web + build + run to the first response (s, lower is better)"
  x-axis ["cs-linux interpreter", "cs-linux JIT", "go-linux interpreter", "go-linux JIT", "Rulidot interpreter", "Rulidot JIT", "cs-linux JIT --cpus 4", "host"]
  y-axis "seconds" 0 --> 557
  bar [388.2, 89.9, 434.4, 530.4, 136.3, 38.5, 76.5, 7.8]
```

Not in the chart (not measured or failed): kakuji interpreter.

<details><summary>Table (seconds)</summary>

| | cs-linux interpreter | cs-linux JIT | go-linux interpreter | go-linux JIT | Rulidot interpreter | Rulidot JIT | kakuji interpreter | cs-linux JIT --cpus 4 | host |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `dotnet new web` | 87.8 | 23.3 | 94.5 | 67.9 | 27.1 | 11.3 | FAIL | 23.5 | 1.7 |
| `dotnet build` (web) | 225.7 | 52.9 | 250.0 | 363.2 | 78.5 | 20.7 | FAIL | 38.8 | 4.4 |
| `dotnet run` to the first response | 74.7 | 13.7 | 89.9 | 99.3 | 30.7 | 6.5 | FAIL | 14.2 | 1.7 |
| a later request | 0.022 | 0.107 | 0.036 | 0.137 | 0.021 | 0.043 | FAIL | 0.069 | 0.007 |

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
  y-axis "milliseconds" 0 --> 90
  bar [33, 63, 26, 82]
```

<details><summary>Tables (milliseconds)</summary>

linux-x64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 21.5 | 33 | 1.3 |
| cs-linux NativeAOT | boots | 94.3 | 110 | 1.1 |
| cs-linux JIT | from a template | 47.5 | 85 | 2.2 |
| cs-linux JIT | boots | 120.8 | 161 | 1.9 |
| go-linux | boots | 53.9 | 63 | 0.7 |

linux-arm64:

| program | start | first result (in program) | whole process | second command |
| --- | --- | ---: | ---: | ---: |
| cs-linux NativeAOT | from a template | 16.5 | 26 | 1.8 |
| cs-linux NativeAOT | boots | 97.0 | 106 | 1.3 |
| cs-linux JIT | from a template | 51.0 | 87 | 2.7 |
| cs-linux JIT | boots | 138.6 | 175 | 2.4 |
| go-linux | boots | 72.2 | 82 | 1.6 |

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
