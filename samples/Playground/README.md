# Playground

A playground for C# and Go in the spirit of SharpLab and the Go Playground:
write a program in the browser, run it, and for C# see what the compiler
made of it as IL, as decompiled C#, or as lowered C#, and what the guest's
.NET JIT made of it as arm64 machine code. Every program runs in
a cs-linux machine of its own, restored from a snapshot and thrown away
after the run.

```sh
cd samples/Playground
dotnet run -c Release
# open http://localhost:5000 (C#), http://localhost:5000/go/ (Go), http://localhost:5000/about/
```

The C# page is laid out like SharpLab (code on the left, results on the
right, with Run, Syntax tree, IL, C#, Lowered C# and JIT Asm, Debug or
Release); the Go page like the Go Playground (Run, Format, Share and
examples over an output pane). Both have Format (Roslyn's formatter for C#,
`gofmt` for Go), examples, syntax highlighting and error marks in the editor,
and a resizable split. The About page explains how a run works.

The first start pulls `mcr.microsoft.com/dotnet/runtime:11.0` (about 80 MB)
into cs-linux's image cache. Go is offered when the host has a `go` command.

## How it works

```
browser ──HTTP──▶ ASP.NET Core (this sample)
                    │ C#: Roslyn, in process        Go: go build (GOOS=linux GOARCH=arm64)
                    ▼
                  Machine.Restore(snapshot) ── one new machine per run
                    │ C#: hand the assembly to the waiting runner, which runs it as `app`
                    │ Go: write the binary, run it as `nobody`
                    ▼
                  stdout, stderr, exit code ──▶ browser
```

Programs are compiled on the host, as the Go Playground does it: compiling
in the guest is minutes, not milliseconds, because the guest's CPU is
emulated.

- **Go** builds a static linux/arm64 binary. The sandbox is the base system
  (no image), saved right after boot with a `nobody` account added. A run
  restores it, writes the binary to `/tmp` and runs it as `nobody`.
- **C#** compiles to an assembly, which needs a .NET runtime in the guest,
  and starting that runtime on an emulated CPU takes seconds. So the sandbox
  starts it once: at startup the machine boots the .NET runtime image and
  starts [the runner](Runner/Runner.cs) (compiled by the playground itself),
  which runs a warm-up program, so that the loader, the console, LINQ and
  string formatting are already compiled in the guest, and then waits on a
  FIFO. That machine is saved. A run restores it, writes the assembly, and
  the restored runner loads it into an `AssemblyLoadContext` and calls its
  entry point, with its standard output and error sent to FIFOs that the
  host's command reads.

- **JIT Asm** has a second .NET sandbox of the same kind, whose runtime
  starts with `DOTNET_JitDisasm=*` and without tiered compilation. Its runner
  does not run the program: it calls `RuntimeHelpers.PrepareMethod` on each
  of the program's methods, and the runtime lists the arm64 code its JIT made
  (fully optimized for Release, minimal optimizations for Debug, as the
  assembly's `DebuggableAttribute` asks). The host keeps the listings of the
  program's own types. This is the guest's real JIT on its real (emulated)
  arm64 CPU, not a model of it.

Because each run gets a fresh machine from the snapshot, nothing a program
does (files, processes, a `reboot`) is seen by the next one.

## Views

| View | C# | Go |
| --- | --- | --- |
| Run | the program's output, exit code and timings; `value.Dump()` and `Inspect(value)` show a value in a box | the same |
| Syntax tree | the nodes and tokens Roslyn parsed, with their spans | |
| IL | the program's types disassembled (ICSharpCode.Decompiler) | |
| C# | the assembly decompiled back to C# | |
| C# (lowered) | decompiled as C# 1: lambdas, async methods, iterators and patterns as the compiler rewrote them | |
| JIT Asm (arm64) | the guest's .NET JIT listing (`DOTNET_JitDisasm`) for the program's methods, compiled without running them | |
| Asm (arm64) | | `go build -gcflags=-S` for the program's package |

The views other than Run follow the code as it is typed. Ctrl+Enter (Go:
Shift+Enter too) runs, Shift+Alt+F formats. The program, the
language, the view and the build are in the page's URL, so a link (Share)
reopens it.

## Speed

On a 4-core x64 cloud machine, with the guest interpreted (no guest JIT):

| | C# | Go |
| --- | --- | --- |
| compile on the host (warm) | 10-90 ms | 40-170 ms |
| restore the snapshot | 30-40 ms | 10-15 ms |
| run hello world in the guest | 0.3-0.5 s | 30-40 ms |
| JIT Asm of a small program | 0.7-1 s | |
| sandbox ready after start | about 5 s, JIT Asm 3 s more (+ the image pull) | 0.2 s |
| snapshot size | 51 MiB, JIT Asm 48 MiB | 14 MiB |

## Security

- A machine gets a default `MachineConfig`: no mounts, no network, no host
  programs. It reaches nothing of the host.
- Programs run as an unprivileged user of the guest (`app` for C#, `nobody`
  for Go), so they cannot reboot the guest or write `/proc/sysrq-trigger`.
- Each run has a time limit (15 s) and an output limit (64 KiB) and gets a
  machine of its own; a run that hits a limit is killed and its machine
  dropped. `MaxConcurrent` machines run at once (half the host's CPUs).
- The guest's code is interpreted by default. `Playground:Jit` can turn on
  `BasicBlock`, which is faster but has the host compile code that the
  guest chose, which is more attack surface for untrusted programs.
- Compiling is on the host: Roslyn only compiles (no analyzers or source
  generators run), and `go build` runs with `GOPROXY=off`, so only the
  standard library can be imported, and with cgo off.

This is a sample, not a hardened service: put it behind a rate limit
before exposing it.

## Configuration

`appsettings.json`, or environment variables such as `Playground__Jit`:

| Setting | Default | |
| --- | --- | --- |
| `Playground:Jit` | `None` | the guest CPU: `None`, `Region` or `BasicBlock` |
| `Playground:Timeout` | `00:00:15` | time limit of a run |
| `Playground:MaxOutputBytes` | `65536` | output limit of a run |
| `Playground:MaxConcurrent` | half the CPUs | runs at once |
| `Playground:Image` | `mcr.microsoft.com/dotnet/runtime:11.0` | the C# guest's image |

`smoke-test.sh` starts the playground and checks a few runs (CI runs it).
