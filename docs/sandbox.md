# The engine in a process of its own

A machine's engine is the translated kernel, the guest's CPUs (the block
JIT's code included) and the guest's memory. In a program of yours it runs
in your process by default, and what keeps the guest in is the correctness of that engine:
see [the block JIT's threat model](speed.md#threat-model-of-the-block-jit).
With `--sandbox`, or `MachineConfig.Sandbox = MachineSandbox.Process`, it
runs in a process of its own that the Linux kernel keeps from everything
else. A guest that broke out of the engine would still have to break out
of that process.

```sh
cslinux --sandbox --image alpine -- sh
```

```csharp
using var vm = new Machine(new MachineConfig { Sandbox = MachineSandbox.Process });
```

It works on Linux on x64 and arm64. `cslinux run` has it by default there;
`--sandbox=none` turns it off. Where such a run cannot have it, because of
an option that does not work with it (below) or a kernel or container
without Landlock or seccomp filters, cslinux says so on stderr and runs the
image without. With `--sandbox` given it fails instead.

Everywhere else it is off by default: the other forms of the `cslinux`
command, `cslinux dockerd` and the library. `CSLINUX_SANDBOX=process` in the
environment turns it on for every machine whose program does not set
`Sandbox` itself, and `CSLINUX_SANDBOX=none` turns `cslinux run`'s off.

## What is where

| process | what runs there |
| --- | --- |
| the engine's | the kernel, the guest's CPUs and their JIT, the guest's memory |
| yours | everything that touches the host: shared directories, the network stack and its rules, host programs, `ExecAsync` and its streams, disks' and volumes' files, images, snapshots' files |

Between them go what the machine's devices carry anyway: vsock packets,
Ethernet frames, console output and disk sectors. So host programs stay
delegates, a disk stays any `Stream`, and network rules stay your code.
Your process treats all of it as hostile, as it does when the engine is
in it, and `tests/CsLinux.Fuzz` feeds it mutated messages
([fuzzing.md](fuzzing.md)).

## What the engine's process can do

It is started from this process's own executable, with nothing inherited
but its sockets, its stderr (a pipe), and the machine's boot template,
which it can only read.

- **Landlock** is applied before the .NET runtime starts, by a launcher
  of about a hundred lines (`src/CsLinux.Core/Sandbox/launcher.c`): no
  write to any file, and reads only of the program, the runtime and the
  system's libraries. Where the host's kernel knows them, TCP, abstract
  Unix sockets and signals to other processes are closed too.
- **seccomp** is applied to every thread before the guest runs. It leaves
  the system calls that memory, threads, clocks and the inherited sockets
  take. Opening a file, making a socket, starting a program, a new
  namespace, `ptrace`, `io_uring`, `bpf` and everything not on the list
  fail; calls of another architecture end the process.
- With direct execution (`--direct`, the default of the `cslinux` command on
  an arm64 Linux host that can), the guest's user code runs in
  processes of its own, each with system call rules of a few lines
  (`src/CsLinux.Core/Jit/Direct/stub.c`). The engine starts the one that
  forks them before its filter is on, so it still can start no program
  after that. They are behind the same Landlock rules and end with the
  engine. The filter then lets two more calls through, `pidfd_open` and
  `pidfd_send_signal` (nothing but SIGKILL, SIGURG and the question whether
  a process is there), and Landlock keeps those signals among the engine
  and these processes; a kernel whose Landlock cannot (before version 6)
  runs the guest without them.
- `no_new_privs`, no core dumps, and an environment with only the
  `DOTNET_*` and `CSLINUX_*` settings and `LD_LIBRARY_PATH`, without
  registry credentials.
- It ends when your process does.

`tests/CsLinux.Tests/SandboxTests.cs` plays a captured engine: it makes
those calls from inside the locked process and checks that each is refused.

**Where it cannot be set up, the machine does not start**: without Landlock or
seccomp (an old kernel, a container whose seccomp profile forbids them),
and on macOS and Windows, `new Machine` throws a `SandboxException` that
says why. It never runs without the wall instead.

## What it does not cover

- The code in your process that serves the machine's devices. A bug there
  is not behind the wall, and what you grant the guest (a shared
  directory, a network destination, a host program) stays granted.
- Side channels between processes of one host, such as the CPU's caches.
- Load: the engine can still use CPU time and memory, and with
  direct execution have processes forked. Use cgroups to bound them.
- `sched_setaffinity` is permitted for every thread the user owns,
  because the engine places its own threads with it: a captured engine
  could move your other processes between CPUs, nothing more.

## What it does not work with

`Display`, `Sound`, `Gpu`, `Shm`, `Wayland` (their host side reads the
guest's memory in place), `Hypervisor` and `Deterministic`. A
machine that asks for one of these with `Sandbox` throws an
`ArgumentException`.

## In your own program

The engine's process is your executable, started again. The library takes
that process over before your `Main` runs:

- **NativeAOT**: by a module initializer. Module initializers of your own
  may run there too.
- **Under the JIT** (`dotnet app.dll`, or an apphost): by a .NET startup
  hook. A project with `PublishAot` turns startup hooks off in its
  `runtimeconfig.json`; the engine is then started with `dotnet exec` and a
  copy of that file with them on.

Where neither can be done, `new Machine` throws a `SandboxException`.
`Machine.EngineProcessId` is the process's id. If the engine's process
ends on its own, `RunAsync` fails with a `SandboxException`.

## What it costs

Measured on a 4 CPU x64 cloud machine with the NativeAOT binary (medians,
the runs alternating):

| | without | `--sandbox` |
| --- | --- | --- |
| `cslinux -- true` from a boot template (25 runs) | 39 ms | 46 ms |
| memory of the two processes, an idle shell (Pss) | 60 MB | 64 MB |
| reading 900 small files of a shared directory (7 runs) | 535 ms | 399 ms |
| copying them into the guest and back out to another shared directory (7 runs) | 1154 ms | 860 ms |
| reading one 100 MB file of a shared directory (5 runs) | 427 ms | 472 ms |

The guest's own work costs nothing more: it does not leave the engine's
process, and hashing and program starts measured the same within the noise.
What could cost is the number of round trips to your process. The threads
that wait for one, the guest's idle kernel and the shared directories'
server, read the socket between the processes themselves, and while
messages come one soon after the other they look for the next for up to
0.1 ms before they sleep. Waking a sleeping processor takes about that
long, so small operations on a shared directory are faster than without
the wall, where these threads sleep at once. They take about a fifth more
processor time than without it. An idle guest's threads sleep.
Under the JIT the engine takes about 50 ms to start, for the second
runtime.
