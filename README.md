# cs-linux

[![CI](https://github.com/guitarrapc/cs-linux/actions/workflows/ci.yml/badge.svg)](https://github.com/guitarrapc/cs-linux/actions/workflows/ci.yml)

A Linux machine inside a .NET process: a real Linux kernel, translated
to C#, that boots on memory of its own and reaches nothing of the host
but what its `MachineConfig` gives it. No daemon, no root, no
hypervisor, no native library.

The kernel is [unkernel](https://github.com/pithings/unkernel)'s (Linux
with an emulated 64-bit ARM processor, as WebAssembly), translated to C#
by [wasm2cs](https://github.com/guitarrapc/wasm2cs) and kept in
[linuxwasm2cs](https://github.com/guitarrapc/linuxwasm2cs). Programs of
the guest are ordinary Linux programs for arm64. cs-linux is the .NET
counterpart of [go-linux](https://github.com/goccy/go-linux), and its
command is `cslinux`, after go-linux's `golinux`.

Where it differs from go-linux, in short: the `cslinux` command runs
the guest's code on a JIT of its own by default (`--jit=block`, which
translates hot basic blocks to x64 or arm64 machine code and
interprets the rest itself; kwemu, the kernel's emulated processor,
still runs a command's first 5 million instructions and each
instruction the JIT does not take), and that JIT works on x64 hosts
too, where go-linux's JITs are for arm64 hosts only. A machine can have
up to 16 CPUs (go-linux: one), and on arm64 hosts `--hypervisor`
runs the guest's programs unchanged in a Hypervisor.framework (macOS) or
KVM (Linux) virtual machine (opt-in). `cslinux --jit=none` on one CPU runs
an interpreter of its own (about twice kwemu's speed; `CSLINUX_INTERP=kwemu` for kwemu's).
The library's default, like go-linux's, is kwemu with no JIT.

## Features

- **A real Linux kernel in your process.** A library call starts a
  machine: pure .NET, no native library, no daemon, no root, no KVM or
  hypervisor, on Linux, macOS and Windows. Each machine has its own
  kernel, processes, file systems and network stack.
- **Any container as one native binary and one file.** An OCI image,
  written to one file by `cslinux save`, runs from that file next to the
  program (`OciImage.Read`): the kernel ships inside a NativeAOT binary,
  and nothing is installed or downloaded where it runs.
- **Secure by default.** A machine's default `MachineConfig` reaches
  nothing of the host. Every file system, network destination and host
  program is granted from C#: network rules are judged on the host for
  each connection, a name resolves only when a rule allows it, a host
  directory cannot be left through `..` or a symbolic link, and the
  guest's memory lies in a guarded reservation of its own. The guest
  kernel is the isolation boundary and a JIT verifier bug could reach the
  host, so on Linux `cslinux run` puts the machine's engine in a
  [locked process of its own](docs/sandbox.md); see the
  [threat model](docs/speed.md#threat-model-of-the-block-jit) for what the sandbox does and does not promise against untrusted guests.
- **Fast to start.** 0.1 s from start to a ready shell with ahead-of-time
  compilation, about 4 ms for one `ExecAsync`; a snapshot of a machine
  just booted is taken in about 30 ms and restores any number of times.
- **JIT.** Two opt-in JITs compile the guest's code: `GuestJit.BasicBlock`
  translates each hot basic block straight to x64 or arm64 machine code
  (a shell loop 14.5 times as fast, `sha256sum` 19.8 times, starting a
  program 1.4 times), and `GuestJit.Region` compiles regions of hot code
  through WebAssembly and IL (3.0 and 8.1 times). The block JIT proves
  each piece of code it makes on its machine code, to keep its memory
  accesses in the guest's memory and its branches in its code, before it
  runs; the `cslinux` command uses it by default. On arm64 hosts,
  `MachineConfig.Hypervisor` (`--hypervisor`, opt-in) runs the guest's
  programs unchanged in a Hypervisor.framework (macOS) or KVM (Linux)
  virtual machine instead.

- **Docker compatible.** OCI images from any registry or from `docker
  save`, a docker-like API in C#, a `cslinux run` command, and the
  Docker Engine API served in your own process, so the `docker` command
  and libraries like Testcontainers run their containers as machines.
- **Networks by name.** Machines on a `MachineNetwork`, and servers of
  your own process, reach each other by name as docker compose services
  do; `Publish` makes a guest port a host port.
- **.NET delegates as Linux programs.** A `HostProgram` is a delegate of
  the host that runs as a process of the guest, at the host's speed.
- **Files and snapshots from C#.** The machine's files through async
  methods of `Machine`, tar archives in and out, and snapshots of a
  running machine, every process included.

## Compared with other ways to run containers

| | cs-linux | Docker | gVisor | Firecracker |
| --- | --- | --- | --- | --- |
| What runs it | a library, in your .NET process | a daemon (dockerd, containerd) | an OCI runtime (`runsc`) under Docker or containerd | a virtual machine monitor, one process per microVM |
| What the host needs | the .NET runtime (none with NativeAOT): no root, daemon or KVM | the daemon, root or a rootless setup | Linux; ptrace, seccomp or KVM | Linux with KVM |
| Host systems | Linux, macOS and Windows on x64 and arm64 (see Requirements) | Linux (macOS and Windows through a Linux VM) | Linux | Linux |
| Kernel of the workload | its own Linux, in the process | the host's | gVisor's own, a reimplementation of Linux's system calls in user space | its own Linux, in a VM |
| Isolation | a machine of its own; nothing of the host but what the `MachineConfig` grants | namespaces, cgroups, seccomp | system calls answered by a user-space kernel | hardware virtualization |
| Workload's processor | emulated arm64, on any host's processor (a JIT on x64 and arm64 hosts: opt-in in the library, the default of `cslinux`; on arm64 macOS and Linux, opt-in, the hypervisor) | native | native | native |
| Images | OCI, linux/arm64 | OCI | OCI | a root file system image |
| One self-contained binary | yes (NativeAOT), with the image as one file beside it | no | no | no |

The price of cs-linux is speed: the guest's processor is emulated, so
programs compute many times slower than on the host (see Speed).
Starting is fast; computing is not.

How each feature compares with go-linux, row by row, is in
[docs/comparison](docs/comparison/README.md).

## Synopsis

The library is the NuGet package `CsLinux` (namespace `CsLinux`), and
the `cslinux` command is the .NET tool `CsLinux.Cli` (see
[From the command line](#from-the-command-line)).

```sh
dotnet add package CsLinux
```

```csharp
using System.Net;
using CsLinux;
using CsLinux.Oci;

// A machine with nothing of the host.
using var vm = new Machine(new MachineConfig());
_ = vm.RunAsync();                                   // boots; completes when the machine stops
var res = await vm.ExecAsync("sh", "-c", "uname -sm && echo hello");
Console.Write(res.Stdout);                           // "Linux aarch64\nhello\n"

// A machine on an OCI image, running its own program, with its
// port published to the host.
using var image = await OciImage.PullAsync("nginx:alpine");
using var web = new Machine(new MachineConfig { Image = image });
_ = web.RunAsync();
await using var server = await web.StartProcessAsync(web.EntrypointCommand());
await web.WaitForAsync("tcp", "127.0.0.1:80");
await using var port = web.Publish("tcp", new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:80");
Console.WriteLine($"nginx at http://{port.LocalEndPoint}/");
```

## OCI images

`OciImage.PullAsync` takes a reference as `docker pull` does (see the
Synopsis), with registry token auth (`OciOptions.Username`/`Password`);
`OciImage.Load` takes an OCI image layout (a directory, or a tar of one)
or a `docker save` archive. Layers may be gzip or zstd. An image is
converted once, into a read-only EROFS file of a cache directory that
every machine on it shares; a machine's changes stay in an overlay in
its own memory. The converted form is go-linux's, so either can open an
image the other converted.

### One file with the container in it

`cslinux save` writes a converted image to one file, and
`OciImage.Read` opens that file again, with nothing converted and no
cache. Shipped next to the program, the image needs nothing pulled
where it runs:

```sh
cslinux save -o alpine.img alpine:3.22
```

```csharp
using var image = OciImage.Read("alpine.img");
using var vm = new Machine(new MachineConfig { Image = image });
_ = vm.RunAsync();
var res = await vm.ExecAsync("cat", "/etc/alpine-release");
// res.Stdout == "3.22.x\n"
```

`OciImage.Read` takes a path, not bytes, so the image cannot be embedded
in the assembly the way go-linux embeds it with `//go:embed`.

### docker's commands in cs-linux

| docker | cs-linux |
| --- | --- |
| `docker pull`, `docker load` | `OciImage.PullAsync`, `OciImage.Load` |
| `docker images`, `docker rmi` | `OciImage.List`, `OciImage.Remove` |
| `docker run IMAGE` | `new Machine(new MachineConfig { Image = image })`, then `StartProcessAsync(vm.EntrypointCommand())` |
| `docker run IMAGE CMD...` | `vm.EntrypointCommand(args)` |
| `docker exec` | `vm.ExecAsync`, `vm.StartProcessAsync` |
| `-e`, `-w`, `-u` | `GuestCommand`'s `Env`, `Dir`, `User` |
| `-p HOST:PORT` | `vm.Publish("tcp", host, guest)` (`"udp"` too) |
| `-v HOST:PATH` | `MachineConfig.Mounts` (`new Mount(hostPath, guestPath, readOnly)`) |
| `-v NAME:PATH` | `MachineConfig.Volumes` (`Volume.Named(name, guestPath)`, or `new Volume(file, guestPath)`) |
| `--network`, `--name`, `--network-alias` | `MachineNetwork`, `NetworkConfig.Name`, `NetworkConfig.Aliases` |
| `--memory` | `MachineConfig.MemoryBytes` |
| `--cpus` | `MachineConfig.Cpus`, and `MachineConfig.CpuLimit` for a fraction |
| `--init` | always: a small init is the first process |
| `-t` | `GuestCommand.Terminal`, `GuestProcess.Resize` |
| `docker cp` | `vm.CopyToAsync`, `vm.CopyFromAsync` (tar archives), or `WriteFileAsync`/`ReadFileAsync` |
| `docker logs` | `GuestProcess.Stdout`, `GuestProcess.Stderr` |
| `docker stop` | `GuestProcess.Signal`, `vm.KillImageProgramsAsync` |
| health check | `vm.WaitHealthyAsync()` |
| `docker commit`, checkpoint | `vm.SnapshotAsync`, `Machine.Restore` (CLI: `--save-snapshot`, `--restore`) |

Several machines on one `MachineNetwork` reach each other by name:

```csharp
var backend = new MachineNetwork();
using var db = new Machine(new MachineConfig { Image = postgres,
    Network = { Join = backend, Name = "db", Aliases = { "database" } } });
using var app = new Machine(new MachineConfig { Image = application,
    Network = { Join = backend, Name = "app" } });
// A program of app connects to db:5432.
```

A name on the network resolves to an address of 198.18.0.0/15, and a
TCP connection to it arrives at the same port of the other machine's
loopback; what a machine reaches outside is still what its rules say.

Servers of your own process join a network the same way, as docker
compose's services do: the machines find them by name, and the process
finds the machines by theirs, with no socket of the host.

```csharp
using var api = backend.Listen("api:8080");                  // app's programs reach http://api:8080/
await using var conn = await backend.DialAsync("db:5432");   // the process reaches db by name
```

What does not work as with docker:

- Images have to have a **linux/arm64** variant, whatever the host's
  processor: the guest's programs are arm64 code, run by kwemu (a
  64-bit ARM processor emulated in the kernel) or by the block JIT.
- The processor is emulated, so programs run many times slower than on
  the host (see Speed).
- The image's program is not process 1: an init is, as with
  `docker run --init`.
- There is no `docker build`.

### From the command line

`cslinux` runs a machine, a command or an image, the way `docker run`
does. Each [release](https://github.com/guitarrapc/cs-linux/releases)
has it built for Linux, macOS and Windows on amd64 and arm64, one native
binary (NativeAOT) in an archive with the licenses and notices of what
it carries ([THIRD-PARTY.md](THIRD-PARTY.md)); or
`dotnet tool install -g CsLinux.Cli`, the same native binary as a .NET
tool. `cslinux version` tells which it is, and `cslinux info` which
features can be used on this host, and why the others cannot (the
hypervisor, say). Nightly builds, attestations
and every option are in [docs/cli.md](docs/cli.md); [docs/usage.md](docs/usage.md)
shows the common commands with clips of what they print.

```sh
cslinux                                               # interactive busybox shell; exit or Ctrl-D powers off
cslinux -c 'uname -a'                                 # run a command, then power off
cslinux -e GREETING=hi --image alpine -c 'echo "$GREETING from $(cat /etc/alpine-release)"'
cslinux -p 8080:80 -c 'printf "HTTP/1.0 200 OK\r\n\r\nhello\n" | nc -l -p 80'
cslinux --allow example.com:80 -c 'wget -qO- http://example.com/ | head -c 100'
cslinux -v "$PWD":/work -w /work --image python:3.13-alpine -- python3 script.py
cslinux --distro debian --data debian.img --allow '*' # Debian with apt, what you install kept in debian.img
cslinux --image debian -t --allow '*'                 # the image's bash; apt-get install procps gives ps and top
cslinux run -p 8080:80 nginx                          # docker-like: run, pull, save -o, images, rmi
cslinux save -o nginx.img nginx                       # one file for a program to open (OciImage.Read)
```

The machine has no network unless `--allow` names what it may reach,
and a published port is on 127.0.0.1 unless the flag names another
address. With `--display` the guest gets a screen, input, sound, a GPU
and video decoding, shown by a web page cslinux serves: Wayland and X
apps and browsers run there ([docs/display.md](docs/display.md)), and
so does Android from a container image ([docs/android.md](docs/android.md)).

### With the docker command

`cslinux dockerd [-H tcp://127.0.0.1:2375|unix://PATH]` serves the
Docker Engine API (API 1.47, namespace `CsLinux.Engine`), so that the
`docker` command, and libraries that speak to a docker daemon, run their
containers as machines of that one process:

```sh
cslinux dockerd -H tcp://127.0.0.1:2375 &
export DOCKER_HOST=tcp://127.0.0.1:2375
docker run --rm alpine echo hello
docker run -d --name web -p 8080:80 nginx
docker logs web && docker stop web && docker rm web
```

A test whose library speaks to docker (Testcontainers, for one) needs
no daemon at all: it serves the API in its own process.

```csharp
using var daemon = CsLinux.Engine.DockerDaemon.Listen("tcp://127.0.0.1:0");
Environment.SetEnvironmentVariable("DOCKER_HOST", daemon.Host);
```

Served are images (pull, load, list, inspect, remove), containers (create,
start, attach, wait, logs, inspect, list, stop, restart, kill, remove,
resize), exec, `docker cp`, networks whose containers find each
other by name and by their aliases (docker compose's service names), and
volumes (`docker volume`, `-v NAME:PATH`, `--mount type=volume`, and
compose's `volumes:`; see [docs/volumes.md](docs/volumes.md)).
Containers reach every public host by default
(`EngineOptions.Network`). Building images and events are not served.

## The MachineConfig

A default `MachineConfig` is a machine that can do nothing outside
itself. Each property gives it one thing:

| Property | What the machine gets |
| --- | --- |
| `Image` | its root file system: a distribution image (`DistroImage.Open`, an erofs or ext4 file system labelled `kwroot`) or an OCI image (`OciImage`) |
| `Mounts` | directories of the host at guest paths; read-only if asked |
| `Disks` | block devices, read-write or read-only |
| `Volumes` | persistent disks of their own, mounted at paths of its root, as docker's volumes (see [docs/volumes.md](docs/volumes.md)) |
| `Network` | what it may reach: `Allow` and `Deny` rules (`new NetworkRule("*.nuget.org", 443)`), and `Permit`, a delegate for what no rule decides; nothing by default. `Connect` carries an allowed connection, to the host's network or to a server in the process. `Join`, `Name` and `Aliases` put it on a `MachineNetwork`. `Proxy` sends the connections through an HTTP proxy, which resolves the names |
| `Programs` | .NET delegates of the host that run as processes of the guest; `MaxHostPrograms` bounds how many run at once |
| `MemoryBytes` | the guest's memory (256 MiB by default) |
| `ExecTimeout`, `MaxExecOutputBytes` | a time limit and an output limit for `ExecAsync` |
| `Jit` | how the guest's code runs: `GuestJit.None` (the default, interpreted), `GuestJit.Region` or `GuestJit.BasicBlock` |
| `Hypervisor` | the guest's programs run unchanged in a virtual machine of the host's hypervisor, Hypervisor.framework on macOS on Apple silicon (the executable needs the hypervisor entitlement) or KVM on Linux on arm64 (access to `/dev/kvm`), up to 15 CPUs; elsewhere `Jit` runs them |
| `Sandbox` | the machine's kernel, CPUs and memory in a process of its own that can open no file, make no connection and start no program (Linux; [docs/sandbox.md](docs/sandbox.md)) |
| `Cpus`, `TrimInterval` | several guest CPUs (the SMP kernel), and giving the memory of the guest's free pages back to the host ([docs/cpus-and-memory.md](docs/cpus-and-memory.md)) |
| `Display` | a display (`/dev/fb0`) of that size and evdev input devices; `Machine.Display` reads its frames and sends keys and pointer events, and `Viewer.DisplayViewer` shows it in a web browser |
| `Gpu` | a virtio-gpu (KMS) on the display: a KMS client's scanout is shown instead of the framebuffer while it has one; with `Gl` it has virgl 3D, rendered and presented by one viewer page (unkernel's GpuRenderer) |
| `Gl` | the guest's GL rendered by the viewer page's WebGL2: the base's vtest forwarder (`kwbox vtest bridge`) is started at boot and its stream goes to one viewer page at a time |
| `Va` | the guest's VA-API decoding done by the viewer page's WebCodecs (unkernel's VA host, bundled); needs `Gpu` |
| `Sound` | a sound card (playback); `Machine.Sound` hands over what the guest plays, and the viewer page plays it |
| `Wayland` | the guest's Wayland apps as windows of their own in the viewer page (`kw.wayland=1`, wland's relay over vsock port 1023 to wland's compositor in the page, buffers through `Shm`); needs `Display` |
| `Shm` | `/dev/kwshm` (unkernel's kwshm): `Machine.Shm` reads and writes the guest's shmem files (`/dev/shm`, memfds a guest program exports) in place, by name or by export id |
| `Cmdline`, `Initrd`, `Console` | the kernel command line, the initramfs, and where the guest's console goes |
| `BootTemplate`, `BootTemplateDirectory` | a start from a saved boot of the same kind of machine instead of a boot (on by default; see [Time to the first result](docs/speed.md#time-to-the-first-result)) |

Some of them depend on the host. `HostFeatures` says which can be used
here, and why the others cannot:

```csharp
foreach (var f in HostFeatures.CheckAll())
    Console.WriteLine($"{f.Kind}: {f.Status} {f.Reason ?? f.Detail}");   // Hypervisor: Unavailable needs an arm64 host, ...

config.Hypervisor = HostFeatures.Check(HostFeatureKind.Hypervisor).IsAvailable;
```

`Mounts`, `Disks`, `Network` and `Programs` are the only ways a machine
reaches outside itself, each as far as it is given. A host directory
mount keeps the guest inside the directory: the host serves it over
9P2000.L, walks paths one name at a time and refuses a symbolic link on
the way, so no path leads out, not through `..` and not through a
symbolic link. The guest sees the host's files as owned by uid 1000. A
file the guest makes shows the user who made it, and `chown` works, as
long as the machine runs; the host's owners never change
([limits](docs/volumes.md#owners-on-a-host-directory)).

The network rules are judged on the host for every connection the guest
makes. With an allow rule the guest gets eth0 on a virtual subnet of its
own (10.0.2.15/24 by DHCP, gateway 10.0.2.2, DNS 10.0.2.3), and a
user-mode TCP/IP stack on the host (a port of go-linux's
`internal/netstack`) terminates the guest's TCP connections and UDP
flows, and makes each one on the host's sockets if the rules allow it.
Deny rules always win, allow rules do not cover private or loopback
addresses unless `AllowPrivateIP` is set, and a name resolves for the
guest only if a rule allows it, to the addresses the host resolved when
the guest asked. Nothing comes in from outside but answers: to serve
from the guest, use `Publish` (`-p`).

```csharp
var config = new MachineConfig();
config.Network.Allow.Add(new NetworkRule("*.nuget.org", 443));
config.Network.Deny.Add(new NetworkRule("10.0.0.0/8"));
```

Of the other properties, `MemoryBytes` and `Jit` bear on security too:
what the machine may use, and whether the host compiles code the guest
chooses.

## Programs of the host as processes of the guest

A `HostProgram` puts an executable file into the guest whose process is
run by a .NET delegate of the host, at the host's speed. To the guest it
is an ordinary process, with a pid, a user, a working directory and
pipes; to the delegate, the guest is a `HostProgramProcess`: its
arguments, environment, files (with the permissions of the process's
user), child processes (`StartAsync`), pipes and connections
(`DialAsync`).

```csharp
var config = new MachineConfig();
config.Programs.Add(new HostProgram("/usr/bin/upper", async (p, ct) =>
{
    string input = await new StreamReader(p.Stdin).ReadToEndAsync(ct);
    await p.Stdout.WriteAsync(Encoding.UTF8.GetBytes(input.ToUpperInvariant()), ct);
    return 0;
}));
using var vm = new Machine(config);
_ = vm.RunAsync();
var res = await vm.ExecAsync("sh", "-c", "echo hello | upper");
```

The guest's end is go-linux's `internal/hostprog/guest` helper (with
`scripts/hostprog/first.patch`),
registered with binfmt_misc. A kill of the process cancels the
delegate's token.

## The machine's files from C#

The guest's file system is worked on in place, as root:
`ReadFileAsync`, `WriteFileAsync`, `StatAsync`, `ReadDirectoryAsync`,
`ReadLinkAsync`, `ExistsAsync`, `CreateDirectoryAsync`, `DeleteAsync`,
`MoveAsync`, `CreateSymbolicLinkAsync`, `CreateHardLinkAsync`,
`SetModeAsync`, `SetOwnerAsync` and `SetTimesAsync`. What a program of
the machine made is read in place, and what the host writes is there for
the next program. Whole trees go in and out as tar archives
(`CopyToAsync`, `CopyFromAsync`).

```csharp
await vm.ExecAsync("sh", "-c", "mkdir -p /work && date > /work/report.txt");
byte[] report = await vm.ReadFileAsync("/work/report.txt");
```

Each call runs a BusyBox program in the guest, with paths passed as
arguments. Errors come back as `FileNotFoundException`,
`DirectoryNotFoundException`, or an `IOException` carrying the guest's
message.

## Snapshots

`vm.SnapshotAsync()` saves a running machine, every process included,
and `Machine.Restore(snapshot, config)` continues it in a new machine,
any number of times. The kernel stops its tasks, and the host copies the
memory pages in use (about 14 MiB right after boot, taken in about
30 ms). A snapshot is written to a file with `WriteTo` and read back
with `MachineSnapshot.Read`.

```csharp
var snapshot = await vm.SnapshotAsync();
using var copy = Machine.Restore(snapshot, new MachineConfig { Image = image });
_ = copy.RunAsync();
```

A snapshot restores only with the kernel build and the image it was
taken with; the memory size and whether the machine has a network
device are the snapshot's. The config's mounts and host programs replace
the snapshot's.

The CLI saves a machine to a file once its command has exited, and
continues it in another `cslinux` process, as often as you like:

```sh
cslinux --save-snapshot m.snap -c 'echo saved > /tmp/note; my-server &'
cslinux --restore m.snap -c 'cat /tmp/note; pgrep my-server'
cslinux --restore m.snap          # or at its console
```

`--restore` takes the same `--image` (or none) the saved machine had,
and `--allow` only for a machine saved with a network. Disks
(`--disk`, `--data`, volumes) and the display's devices are not carried
in a snapshot, so neither option takes them. A restore to the first
command's answer takes 66 to 80 ms for the whole Native AOT process
(15 MB file).

## Speed

Measured on x64 (4 cores), the NativeAOT `cslinux`:

| | |
| --- | ---: |
| `new Machine()` to the first `ExecAsync` result, from a boot template | about 13 ms (80 ms when it boots; go-linux 68 ms) |
| boot of the base system to a ready shell | 0.1 to 1 s (with and without ahead-of-time compilation) |
| one `ExecAsync` | about 4 ms |
| snapshot of a machine just booted (14 MiB) | about 30 ms |

The guest's processor is emulated: without a JIT, a shell loop of the
guest runs as fast as go-linux's interpreter on the same kernel (2.3 s
against 2.5 s for 20,000 iterations). Use `dotnet publish` (NativeAOT, or
ReadyToRun) rather than `dotnet run`, whose JIT does not optimize the
emulator's very large methods.

`MachineConfig.Jit` compiles the guest's code. Both JITs are off by
default in the library, since they map executable memory into the
process and compile code the guest chooses; the `cslinux` command turns
the block JIT on.

- `GuestJit.BasicBlock` (`--jit=block`) translates each basic block of
  the guest's code once it has started 4 times (8 on arm64 hosts), with
  the hot blocks it branches to, into x64 machine code on x64 hosts and
  arm64 machine code on arm64 hosts (Linux and Windows; macOS on arm64). A shell loop ran
  14.5 times as fast, `sort` 6.7 times, `sha256sum` 19.8 times, and
  starting a program 1.4 times. Each translation is proved on its
  machine code before it runs: every memory access goes through the
  software TLB of the guest's page tables, every branch stays in the
  code or goes to the runtime's entry points, and no host address
  reaches the guest. Translations can be checked against the interpreter
  while a workload runs, and a disagreement is kept as a bundle that
  reproduces it. Until then a block runs on the JIT's own interpreter,
  and kwemu runs each instruction neither takes; `cslinux` also leaves
  each command's first 5 million instructions to kwemu
  (`MachineConfig.JitWarmup`), since a short command ends before
  translating would pay for itself.
- `GuestJit.Region` (`--jit`) compiles regions of hot code: once a block
  has run 2^17 instructions, the emulator compiles it with the hot
  blocks it branches to into WebAssembly, which the host compiles to IL.
  A shell loop ran 3.0 times as fast, `sort` 2.6 times and `sha256sum`
  8.1 times. It needs dynamic code, so not under NativeAOT.

How the JITs work, their security and threat model, how translations
are checked, and the benchmarks against go-linux are in
[docs/speed.md](docs/speed.md).

## Requirements

The .NET 11 SDK. The translated kernel,
[linuxwasm2cs](https://github.com/guitarrapc/linuxwasm2cs), comes from
nuget.org as the package `LinuxWasm2Cs`.

```sh
git clone https://github.com/guitarrapc/cs-linux
cd cs-linux
dotnet publish src/CsLinux.Cli -c Release -r linux-x64 -o out   # one native binary (NativeAOT, ~57 MB)
out/cslinux
# ReadyToRun on the .NET runtime instead (the Region JIT needs it):
#   dotnet publish src/CsLinux.Cli -c Release -r linux-x64 --self-contained false -p:PublishAot=false -o out
# tests: scripts/smoke-test.sh out/cslinux && dotnet test tests/CsLinux.Tests
```

### Host systems

Linux x64 is tested in CI (`dotnet test` and the smoke test), and
Windows x64, Windows arm64 and Linux arm64 run the NativeAOT binary with
`--jit=block` in CI (Linux arm64 also the JIT tests). Each
release builds the NativeAOT binary for linux-x64, linux-arm64,
osx-arm64, osx-x64, win-x64 and win-arm64 and runs the smoke test
(`scripts/smoke-test.sh`) on each, on its own runner. Windows x64 is also
tested by hand: the NativeAOT binary (`-r win-x64`, which needs the
Visual Studio C++ build tools) and `dotnet test`.

The x64 binaries (linux-x64, osx-x64, win-x64) are built for x86-64-v3:
a processor with AVX2, BMI1/2 and FMA (Intel Haswell or AMD Excavator,
2013, and later). Publish with `-p:IlcInstructionSet=x86-64-v2` for an
older one.

What runs on each host, with which back end, and which guest programs
have been run is in [docs/compatibility.md](docs/compatibility.md).

On Windows, as with go-linux:

- A host directory (`-v`, `Mounts`) has no Linux permissions: the guest
  sees 0777, or 0555 for a read-only file, and `chmod` changes only
  whether the file is read-only. Its names are case-insensitive, and a
  name Windows cannot keep (with `\` or `:`, or ending in `.` or a
  space) is refused.
- A symbolic link in a host directory needs Developer Mode (or an
  administrator).

A host path may hold a drive's colon: `--put C:\dir:/work` splits at the
last colon and `--get /work:C:\dir` at the first.

## License

cs-linux's own code is under the MIT license ([LICENSE](LICENSE)).
Parts of it are ports of go-linux (MIT); [THIRD-PARTY.md](THIRD-PARTY.md)
lists them.

The kernel it runs is not. [linuxwasm2cs](https://github.com/guitarrapc/linuxwasm2cs)
is the Linux kernel that unkernel builds, with the BusyBox system of its initramfs, translated
from WebAssembly to C#. Linux and BusyBox are under the GNU General
Public License, version 2 (GPL-2.0-only), and translating them into
another language does not change that: the generated C# is a work based
on them, under the same license, and every program built with cs-linux
contains it.

- **Running it yourself is fine.** The GPL-2.0's conditions apply to
  distributing the program, and running it is not distributing it.
- **Distributing a binary needs care.** A binary built with cs-linux
  carries the kernel's GPL-2.0 code: it has to be distributed on the
  GPL-2.0's terms, which include offering the complete corresponding
  source. Check with whoever advises you on licenses before you
  distribute one. [THIRD-PARTY.md](THIRD-PARTY.md) names what the kernel
  holds and where its complete source is, at the revisions built; the
  `cslinux` archives of the releases and the NuGet packages carry it with
  the license texts (`licenses/`).

This section explains, it is not legal advice; the license texts decide.
