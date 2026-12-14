# cs-linux

cs-linux boots a Linux machine inside a .NET process, the way
[go-linux](https://github.com/goccy/go-linux) does for Go. It takes
[unkernel](https://github.com/pithings/unkernel)'s Linux kernel, an arm64 Linux with an
emulated CPU built as WebAssembly, and translates it into C# with
[wasm2cs](https://github.com/guitarrapc/wasm2cs). Nothing is interpreted and no code is
generated at run time.

The command is `cslinux`, after go-linux's `golinux`.

```
$ cslinux -c 'uname -a'
Linux unkernel 7.3.8+ #a9be400c86b1 Sun Dec  6 00:19:17 UTC 2026 aarch64 Linux
```

日本語の説明は[下](#日本語)にあります。

## Requirements

- .NET 11 SDK
- Linux, macOS or Windows on x64 or arm64. Guest memory is reserved with mmap or
  VirtualAlloc.

## Build

wasm2cs is a git submodule (`external/wasm2cs`): its runtime is a dependency, and its
translator generates the kernel.

```
git clone --recursive https://github.com/guitarrapc/cs-linux   # or: git submodule update --init
scripts/gen-kernel.sh                  # download unkernel (sha256 pinned), translate into src/CsLinux.Kernel/Generated
dotnet publish src/CsLinux.Cli -c Release -r linux-x64 --self-contained false -o out
out/cslinux                            # interactive busybox shell; Ctrl-] stops the machine
```

## cslinux

| option | meaning |
| --- | --- |
| `-m <MiB>` | guest memory (default 256) |
| `--cmdline <text>` | kernel command line (default from the kernel bundle) |
| `--initrd <file>` | initramfs (cpio) instead of the bundled busybox one |
| `--disk <file>` / `--disk-ro <file>` | attach a block device |
| `--distro <file>` | boot a distribution image (an erofs or ext4 file system labelled `kwroot`, as unkernel publishes them) as the root, under an overlay kept in memory |
| `--jit`, `--jit=block` | compile the guest's hot code to .NET code: `--jit` (or `--jit=region`) the guest CPU's region JIT (`MachineConfig.Jit = GuestJit.Region`), `--jit=block` the guest's arm64 basic blocks (`GuestJit.BasicBlock`); without it the guest CPU interprets |
| `--image <image>` | run in a linux/arm64 OCI image: a reference (`alpine`, `ghcr.io/o/r:tag`), pulled once, or a path (an OCI layout directory or tar, a `docker save` tar, or a converted image). Without a command, the image's entrypoint runs. Images are cached in `CSLINUX_IMAGE_CACHE` or the user's cache directory; `CSLINUX_REGISTRY_USER`/`CSLINUX_REGISTRY_PASSWORD` log in |
| `-c, --command <cmd>` | run `sh -c <cmd>` in the guest; its stdout, stderr, stdin and exit code become cslinux's |
| `-- <program> [args...]` | run a program in the guest the same way |
| `-e KEY=VALUE` / `-w <dir>` / `-u <user>` | environment, working directory and user of the command |
| `-t, --tty` | run the command on a terminal (pty) of the guest |
| `-v, --volume <host>:<guest>[:ro]` | mount a host directory at a guest path, read-only with `:ro` (repeatable) |
| `--put <host>:<dir>` / `--get <path>:<host>` | copy a host file or directory into the guest before the command, or out of it afterwards |
| `-p, --publish [<ip>:]<host port>:<guest port>[/udp]` | carry TCP connections, or with `/udp` datagrams, to a host port (127.0.0.1 unless `<ip>` is given) to a guest port (repeatable) |
| `--allow <host>[:<port>]` | let the guest reach a host: a name, `*.suffix`, an address, a prefix or `*` (repeatable; default: no network) |
| `--deny <host>[:<port>]` | block a host whatever `--allow` says (repeatable) |
| `--allow-private-ip` | let the `--allow` rules cover private and loopback addresses too |
| `--console` | with a command, also show the guest's console (boot log) on stderr |
| `--timeout <sec>` | stop the machine after this many seconds (exit code 124 with a command) |

```
cslinux -v ./src:/work -v ./data:/data:ro -w /work -c 'ls; wc -l /data/*.csv'
cslinux -p 8080:80 -c 'httpd -f -p 80'
cslinux --allow example.com:80 -c 'wget -qO- http://example.com/ | head -c 100'
cslinux --image alpine -c 'cat /etc/os-release'      # pulled from Docker Hub once, then cached
cslinux run -p 8080:80 nginx                          # docker-like: run, pull, save -o, images, rmi
docker save alpine:latest --platform linux/arm64 -o alpine.tar && cslinux --image alpine.tar -c 'cat /etc/os-release'
```

## Network

By default the guest has no network. With an allow rule (`MachineConfig.Network.Allow`, CLI
`--allow`) it gets eth0 on a virtual subnet of its own: 10.0.2.15/24 by DHCP, gateway
10.0.2.2, DNS 10.0.2.3. A user-mode TCP/IP stack on the host (a port of go-linux's
`internal/netstack`) terminates the guest's TCP connections and UDP flows and makes each
one on the host's sockets, if the rules allow it. Deny rules always win. Allow rules do not
cover private or loopback addresses unless `AllowPrivateIP` is set. `NetworkConfig.Permit`
decides what no rule decides, and `NetworkConfig.Connect` makes the host's end of what is
allowed: a `Stream` to somewhere else, or to a server in this process (for UDP, each write and
read one datagram). A rule for a name permits the addresses the host resolved
when the guest asked, so a name cannot resolve one way when it is judged and another way
when it is used. Nothing comes in from outside but answers: to serve from the guest, use
`Publish` (`-p`).

```csharp
var config = new MachineConfig();
config.Network.Allow.Add(new NetworkRule("*.nuget.org", 443));
config.Network.Deny.Add(new NetworkRule("10.0.0.0/8"));
```

Machines on a `MachineNetwork` reach each other by name, as containers on a docker network
do: `Network = { Join = backend, Name = "db", Aliases = { "database" } }`. A name resolves to
an address of 198.18.0.0/15, and a TCP connection to it arrives at the same port of the other
machine's loopback. The network carries nothing else, and what a machine reaches outside is
still what its rules say. `MachineNetwork.Listen("name:port")` puts a server of this process on
the network, `DialAsync("name:port")` connects this process to a member, and
`Disconnect`/`Connect` take a machine off it for a while. A machine's host name is its name on
the network.

## Library

The library `src/CsLinux.Core` (namespace `CsLinux`: `Machine`, `MachineConfig`) can be
used directly:

```csharp
using CsLinux;

using var machine = new Machine(new MachineConfig());
var run = machine.RunAsync();                       // boots; completes when the machine stops

var r = await machine.ExecAsync("uname", "-a");     // ExecResult(Stdout, Stderr, ExitCode, Signal)
Console.Write(r.Stdout);

// Streaming: stdin, stdout and stderr of a running program.
await using var p = await machine.StartProcessAsync(new GuestCommand("sh", "-c", "cat | wc -c") { Env = ["FOO=bar"], Dir = "/tmp" });
p.WriteStdin("hello"u8);
p.CloseStdin();
Console.Write(await new StreamReader(p.Stdout).ReadToEndAsync());
var status = await p.Exited;                        // GuestExitStatus(ExitCode, Signal)

// A TCP connection to a port inside the guest (no network device needed); also "unix" and a
// socket's path, or "udp", where each Write is one datagram and each Read one.
await using var conn = await machine.DialAsync("tcp", "127.0.0.1:8080");
```

Files go in and out as tar archives (`CopyToAsync`, `CopyFromAsync`), or one at a time
(`WriteFileAsync`, `ReadFileAsync`). `MachineConfig.ExecTimeout` and `MaxExecOutputBytes`
bound what `ExecAsync` runs. `GuestCommand.Terminal` runs a program on a pty.
`Machine.Publish` listens on a host port and carries each connection to a guest port
(`Publish("udp", ...)`: each sender's datagrams are one flow to the guest port), and
`WaitForAsync` waits until a server of the guest takes connections.

The guest's file system is worked on in place, as root: `StatAsync`, `ReadDirectoryAsync`,
`ReadLinkAsync`, `ExistsAsync`, `CreateDirectoryAsync`, `DeleteAsync`, `MoveAsync`,
`CreateSymbolicLinkAsync`, `CreateHardLinkAsync`, `SetModeAsync`, `SetOwnerAsync` and
`SetTimesAsync`. Each one runs a BusyBox program in the guest, with paths passed as
arguments. Errors come back as `FileNotFoundException`, `DirectoryNotFoundException`, or an
`IOException` carrying the guest's message.

Host directories are mounted with `MachineConfig.Mounts`
(`new Mount(hostPath, guestPath, readOnly)`, CLI `-v`). The host serves each one over
9P2000.L on vsock port 564 (a port of go-linux's `internal/p9` and `internal/hostfs`), and
the guest mounts it as root after boot, before the first program the host starts. A mount
that fails fails that first `ExecAsync` or `StartProcessAsync`. The guest sees every file as
owned by uid 1000. Nothing in a mount leads outside the host directory: paths are walked one
name at a time and a symbolic link on the way is refused, so a link is only ever resolved by
the guest, inside its own tree.

A distribution image (an erofs or ext4 file system labelled `kwroot`, as unkernel publishes
them) boots as the machine's root with `MachineConfig.Image = DistroImage.Open(path)` (CLI
`--distro`). The base system's init mounts it under an overlay kept in memory and runs the
distribution's init, which starts the session service (`/usr/bin/kwbox tty serve`). Mounts,
host programs and snapshots work in it; the guest's own tools (`mount`, `mountpoint`, `nc`, ...)
are the distribution's.

OCI images run with `MachineConfig.Image = await OciImage.PullAsync("alpine")` or
`OciImage.Load(path)` (CLI `--image`). A pull takes a docker-style reference and supports
registry token auth. A load takes an OCI image layout (a directory, or a tar of one) or a
`docker save` archive. Layers may be gzip or zstd. The image must be linux/arm64. Its layers are converted once into a
read-only EROFS image, which is cached. The machine boots its base system, mounts the image
under an in-memory overlay, and runs every program in the image's root as the image says
(user, environment, working directory). Programs get a PID namespace with an init, as with
`docker run --init`. `EntrypointCommand(args)` is the image's own program, and
`WaitHealthyAsync` waits for the image's health check to pass. File operations,
copies, mounts and host programs work in the image's root as well. The converted form is
go-linux's, so either can open an image the other converted. `KillImageProgramsAsync` ends
the programs left running in the image, as a container's end does.

The CLI also takes docker-like commands: `cslinux run [options] IMAGE [ARG...]` (the options
above plus `--entrypoint` and `-i`; 512 MiB by default; Ctrl-C sends the image's stop signal
and SIGKILL 10 s later), `cslinux pull IMAGE...`, `cslinux save -o FILE IMAGE`,
`cslinux images` and `cslinux rmi IMAGE...`.

`cslinux dockerd [-H tcp://127.0.0.1:2375|unix://PATH]` serves the Docker Engine API (API
1.47), so the docker command and docker libraries (testcontainers and the like) run
containers as machines of this process, with no docker daemon:

```
cslinux dockerd &
DOCKER_HOST=tcp://127.0.0.1:2375 docker run --rm alpine echo hello
```

It serves images (pull, list, inspect, remove), containers (create, start, attach, wait,
logs, inspect, list, stop, restart, kill, remove, resize), exec, `docker cp` and networks. In
the library this is `CsLinux.Engine.DockerDaemon.Listen(address)` (or `DockerEngine` on your
own connections). Containers reach every public host by default (`EngineOptions.Network`).
Containers on a user-defined network reach each other by name and alias (compose's services
do). Building images, volumes
and events are not served.

Host programs (go-linux's `Program`) are .NET delegates that the guest runs as its own
programs. `MachineConfig.Programs.Add(new HostProgram("/usr/local/bin/hello", async (p, ct) =>
{ ...; return 0; }))` puts an executable file at that path; each guest process that executes it
runs the delegate on the host, with a `HostProgramProcess` for its arguments, environment,
standard streams, files, child processes (`StartAsync`), pipes and connections (`DialAsync`),
all carried out by the guest's kernel for that process under its permissions. The guest's end
is go-linux's `internal/hostprog/guest` helper, registered with binfmt_misc; it talks to the
host over vsock port 1019. A kill of the process cancels the delegate's token.

A running machine is saved with `SnapshotAsync()` and started again from that point with
`Machine.Restore(snapshot, config)`, as with go-linux's `Snapshot`/`Restore`. The kernel stops
its tasks, and the host copies the memory pages in use (about 14 MiB right after boot, taken in
about 30 ms). The processes that were running go on in the restored machine. One snapshot
restores into any number of machines, each a copy of its own, and a restored machine takes
snapshots too. `WriteTo(stream)` and `MachineSnapshot.Read(stream)` keep a snapshot in a file.
A snapshot restores only with the kernel build and the image it was taken with; the memory
size and whether the machine has a network device are the snapshot's. The config's mounts and
host programs replace the snapshot's.

```csharp
var snapshot = await machine.SnapshotAsync();
using var copy = Machine.Restore(snapshot, new MachineConfig { Image = image });
_ = copy.RunAsync();
```

Commands go to the session service of the base system (kwtty, AF_VSOCK port 1022) over a
host-side virtio-vsock implementation, as in go-linux.

## Host side

The host implements the kernel's imports, the same ABI that go-linux implements:

- A WASI subset: console, clock, random, the initrd file, and idle poll.
- Context switches: one .NET thread per kernel stack, with a semaphore handoff in
  `wasm_switch_to`. Threads of ended tasks run new ones, and on Linux a switch wakes its
  target on the CPU it leaves.
- An IRQ word that the host ORs bits into.
- Block devices.
- Network: Ethernet frames to and from a user-mode TCP/IP stack (see above).
- vsock: the host end of virtio-vsock, which carries the session protocol for commands.
- Absent devices answer `ENODEV`.

## Performance

The kernel is 15,395 wasm functions, about 53 MB of C#. Roslyn compiles it in about 75
seconds.

Use `dotnet publish` (ReadyToRun) rather than `dotnet run`. The emulator's
dispatch functions are very large, and the JIT compiles methods over its size limits
without optimization (MinOpts). ReadyToRun compiles them ahead of time with full
optimization. NativeAOT also works and produces a single binary of about 20 MB:

```
dotnet publish src/CsLinux.Cli -c Release -r linux-x64 -p:PublishAot=true -o out-aot
```

wasm2cs can also split large blocks and loops of a function into methods of their own
(`--outline <bytes>`, off by default), so that no method reaches the JIT's limits.
`WASM2CS_OUTLINE=16000 scripts/gen-kernel.sh` generates the kernel that way. Each call into
an outlined region copies the variables it uses in and out of a frame struct, which costs
more than it saves once the code is compiled ahead of time (the shell loop takes 3.8 s
with ReadyToRun), so the published build does not use it.

### Guest JIT

`MachineConfig.Jit = GuestJit.Region` (`--jit`) is go-linux's RegionJIT: once a block of guest
code has run 2^17 instructions, the guest CPU (kwemu) translates it with the hot blocks it
branches to into a small integer-only WebAssembly module, and the host compiles that to IL
(`System.Reflection.Emit.DynamicMethod`), which .NET's JIT compiles to native code. The compiled
method goes straight into the kernel's function table, with no trampoline. A 32-bit guest address
plus the memory's 4 GiB guard region cannot leave the reservation, so most memory accesses need
no check; the rest are checked against the guest's memory. Loops return to the host now and then
so a stopped machine can unwind. Modules with floating point, and regions too big for .NET to
optimize (its MinOpts limits), are refused and interpreted. `Machine.JitStats` counts what it
did. It needs dynamic code, so it is off under NativeAOT.

`MachineConfig.Jit = GuestJit.BasicBlock` (`--jit=block`) is go-linux's BasicBlockJIT: the host
takes over kwemu's `kw_run` (wasm2cs's `--table-calls` routes the kernel's calls to it through
function table slots) and translates each guest arm64 basic block that has run 16 times into a
`DynamicMethod`, together with the hot blocks on its page that it branches or returns to (up to
32 blocks, 512 instructions), branches between them being IL branches and loops staying inside
the method. The guest registers a method uses most live in IL locals, the others in memory; flags
are computed only where they are read. Loads and stores go through a two-way software TLB, checked
inline (a miss walks the guest's page tables). A block branching to translated code tail-calls it through a jump cache; a store into a
code page drops its translations. What the translator does not know (floating point, system
instructions, pair exclusives) runs on kwemu in stretches, kwemu also taking every fault and
syscall. Exclusive loads and stores run translated when they sit in one block with only register
work between, else on kwemu with its own monitor. Translations stay valid across processes: a
page's blocks are checked again (by walking the page tables) after a flush, not dropped. The blocks
are compiled on threads of the pool, the busiest first; kwemu runs a block until its code is ready.
`CSLINUX_BBJIT_VERIFY=1` runs each store-free block on both and compares.

On Linux x64 the blocks are instead translated straight to x64 machine code, in an executable
arena, when they are found hot (`Jit/Block/NativeEmitter.cs`, with its own small assembler,
`X64.cs`): sp, x30, x0-x3, x19, x20 and x29 stay in host registers throughout (a loop may borrow
the register of one it barely uses for a busier guest register), so regions hand nothing over
between them, and the instruction budget lives in a register.
Results are computed in the destination's register, flags are taken from the host's (a compare and
its `b.cond` become `cmp` and `jcc`), and the TLB check is inline with the access folded into its
addressing. Accesses through sp, and through a base register that a loop leaves alone or steps by
a constant, first compare against the page that register last found (one compare instead of a TLB
lookup). Each exit to a known pc links straight to the region there (a slot checked against a
link generation that flushes move on), returns and other indirect branches remember their last two
targets, and the rest go through a jump cache of their own (Fibonacci-hashed, so code a page apart
no longer shares entries). Arm64 hosts and `CSLINUX_BBJIT_NATIVE=0` keep the IL backend
(like the region JIT, the block JIT is off under NativeAOT).

`bench/CsLinux.Bench` runs go-linux's `BenchmarkGuest` workloads over and over in one machine,
as Go's `b.Loop()` does (`dotnet publish bench/CsLinux.Bench -c Release -r linux-x64`, then run
it with no option, `--jit` or `--jit=block`). Each workload runs until its runs stop getting faster
(.NET recompiles the kernel's hot methods in tiers for many seconds: spawning's first runs take
three times its last), then the median of its next runs counts. On x64 (4 cores):

| | interpreter | `--jit` (region) | `--jit=block` | go-linux (arm64, its README): RegionJIT / BasicBlockJIT |
| --- | --- | --- | --- | --- |
| shell loop, 100,000 iterations | 12.2 s | 5.05 s (2.4×) | 0.88 s (13.9×) | 2.1× / 12.8× |
| `/proc/uptime` read, 20,000 times | 3.16 s | 1.54 s (2.1×) | 0.26 s (12.2×) | |
| `seq 100000 \| sort -r` | 4.41 s | 2.34 s (1.9×) | 0.77 s (5.8×) | 1.7× / 4.1× |
| `dd 16M \| sha256sum` | 2.06 s | 0.29 s (7.1×) | 0.123 s (16.8×) | 6× / 12× |
| `dd 32M` to a file, `cat`, `rm` | 14.9 ms | 13.5 ms (1.1×) | 13.7 ms (1.09×) | — / 1.1× |
| `/bin/true` 300 times | 112 ms | 221 ms (0.5×) | 72.7 ms (1.54×) | — / 1.4× |

(`--jit=block` on x64: the native backend. Medians of three interleaved rounds; this machine's
timings vary by 10–20% from run to run, more for the short ones.) The basic blocks pass go-linux's
arm64 figures for the shell loop (13.9× against 12.8×), sha256sum (16.8× against 12×), sort and
process spawning (1.54× against 1.4×; 2.3×, 1.6× and 1.54× in the three rounds), and match them
for files. Spawning is mostly the kernel: a kernel task runs on a .NET thread of its own, and
starting one took about 230 µs before it ran, so the thread of an ended task runs the next new
one; a switch wakes its target on the CPU it leaves (waking a thread on another, idle CPU took
about 35 µs here); and the TLB range flush the kernel makes for each page it maps no longer
walks pages without translations. That made spawning about twice as fast in every mode. What
remains in translated code is mostly the soft TLB check on loads and stores whose base register
moves from page to page (a quarter of the loop's time), which go-linux, running arm64 code on
arm64, does not need.

kwemu keeps forming regions as processes come and go (a few to twenty-odd per run here), and
.NET takes tens of milliseconds over each. So .NET compiles them on a thread of the pool, and
kwemu interprets a region until its code is ready. Process spawning runs at half the
interpreter's speed: kwemu does more work for each process with the region JIT on, which the
faster task switches above left as it was. go-linux's figures are from its README; its
JIT runs only on arm64 and was not measured here. Ours is IL, so it runs on x64 and arm64 hosts
alike.

Times measured inside the guest:

| | shell loop, 20,000 iterations | `dd 8M \| sha256sum` |
| --- | --- | --- |
| cslinux, `dotnet run` (JIT) | 3.5 s | 1.8 s |
| cslinux, JIT, kernel generated with `WASM2CS_OUTLINE=16000` | 3.8 s | 1.2 s |
| cslinux, published (ReadyToRun) | 2.2 s | 1.0 s |
| cslinux, NativeAOT (`-p:PublishAot=true`) | 2.3 s | 1.0 s |
| go-linux (wasm2go, same kernel) | 2.5 s | 1.3 s |

## Comparison with go-linux

Feature and implementation tables (in Japanese) are in [docs/comparison](docs/comparison/README.md). They are updated together with the code.

Ported and embedded works (go-linux, unkernel) and their licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Layout

| path | contents |
| --- | --- |
| `external/wasm2cs` | wasm2cs (submodule): the translator and the runtime the generated code uses |
| `src/CsLinux.Kernel` | the translated kernel (generated by `scripts/gen-kernel.sh`) |
| `src/CsLinux.Core` | host: devices, tasks, `Machine` (namespace `CsLinux`) |
| `src/CsLinux.Cli` | `cslinux` command |
| `bench/CsLinux.Bench` | go-linux's guest benchmarks, repeated in one machine |
| `tests/CsLinux.Tests` | xunit tests that boot a machine (file API, waits, host programs, OCI images, the Docker Engine API) and test the network rules and a registry pull |
| `scripts/smoke-test.sh` | boots the machine and checks commands, files, volumes, ttys and published ports |
| `.github/workflows` | CI and the `actions.lock` check; see [docs/github-actions.md](docs/github-actions.md) |

---

## 日本語

cs-linux は [go-linux](https://github.com/goccy/go-linux) の .NET 版です。
[unkernel](https://github.com/pithings/unkernel) の Linux カーネル（arm64 の CPU
エミュレータ込みの wasm）を [wasm2cs](https://github.com/guitarrapc/wasm2cs) で C# に
変換し、.NET プロセスの中で起動します。コマンド名は go-linux の `golinux` にならって
`cslinux` です。

### 使い方

```
git clone --recursive https://github.com/guitarrapc/cs-linux   # wasm2cs はサブモジュール
scripts/gen-kernel.sh            # カーネル wasm を取得（sha256 固定）して C# に変換
dotnet publish src/CsLinux.Cli -c Release -r linux-x64 --self-contained false -o out
out/cslinux                      # busybox シェル。Ctrl-] で停止
out/cslinux -c 'uname -a'        # コマンドを実行して終了（stdout/stderr/終了コードを返す）
echo hi | out/cslinux -- wc -c
out/cslinux -v ./src:/work -v ./data:/data:ro -c 'ls /work /data'   # ホストのディレクトリをマウント（:ro で読み取り専用）
out/cslinux -p 8080:80 -c 'httpd -f -p 80'   # ホストの 127.0.0.1:8080 をゲストの TCP 80 番へつなぐ（UDP は -p 5353:53/udp）
out/cslinux --allow example.com:80 -c 'wget -qO- http://example.com/ | head -c 100'   # 許可した宛先にだけ通信できる
out/cslinux --image alpine -c 'cat /etc/os-release'   # Docker Hub から一度だけ pull してキャッシュ
out/cslinux --image alpine.tar -c 'cat /etc/os-release'   # docker save した linux/arm64 のイメージの中で実行
out/cslinux run -p 8080:80 nginx   # docker 風: run、pull、save -o、images、rmi
```

`--allow`（API では `MachineConfig.Network`）を指定すると、ゲストに eth0（DHCP で
10.0.2.15/24、ゲートウェイ 10.0.2.2、DNS 10.0.2.3）ができます。ホスト側のユーザーモード
TCP/IP スタック（go-linux の `internal/netstack` の移植）がゲストの TCP/UDP を終端し、
規則が許すものだけホストのソケットで接続します。`--deny` は常に優先し、プライベート
アドレスとループバックは `--allow-private-ip` がないと許可されません。指定がなければ
ネットワークはありません。API では `NetworkConfig.Permit` が規則の決めない宛先を判定し、
`NetworkConfig.Connect` で許可された接続の行き先を別の宛先やこのプロセス内のサーバーへの
`Stream` に差し替えられます（UDP は読み書き 1 回が 1 データグラム）。

`MachineNetwork` に参加したマシン同士（`Network = { Join = backend, Name = "db", Aliases = { "database" } }`）は、
docker ネットワーク上のコンテナのように名前で通信できます。名前は 198.18.0.0/15 のアドレスに
解決され、そこへの TCP 接続は相手のマシンのループバックの同じポートに届きます。外向きの通信は
各マシンの規則のままです。`MachineNetwork.Listen("name:port")` でこのプロセスのサーバーも
ネットワークに置け、`DialAsync("name:port")` でこのプロセスから接続できます。ゲストの
ホスト名はネットワーク上の名前になります。

`-v <host>:<guest>[:ro]`（API では `MachineConfig.Mounts`）はホストのディレクトリを
ゲストにマウントします。ホストが vsock 564 番で 9P2000.L サーバーを動かし、起動後、
最初のコマンドの前にゲストの root が `kwbox 9p` でマウントします。ゲストからはすべて
uid 1000 の所有に見えます。パスは 1 要素ずつたどり、途中の symlink は拒否するので、
マウントからホストのディレクトリの外へは出られません。

`--distro <ファイル>`（API では `MachineConfig.Image = DistroImage.Open(path)`）は、kwroot
ラベルの erofs または ext4 のディストリビューションのイメージ（unkernel が配布する形式）を
root として起動します。ベースの init がメモリ上の overlay の下にマウントしてディストリビュー
ションの init を実行し、その init がセッションサービス（`/usr/bin/kwbox tty serve`）を起動
します。マウント、ホストプログラム、スナップショットも使えます。

`--image <イメージ>`（API では `MachineConfig.Image = await OciImage.PullAsync("alpine")`
または `OciImage.Load(path)`）で linux/arm64 の OCI イメージの中でコマンドを実行します。
`alpine` のような参照ならレジストリから一度だけ pull し（トークン認証対応）、パスなら
OCI イメージレイアウト（ディレクトリまたは tar）か `docker save` の tar を読みます。レイヤーは一度だけ読み取り専用の
EROFS イメージに変換してキャッシュします。ゲストはベースシステムで起動し、イメージを
メモリ上の overlay の下にマウントして、イメージの指定どおり（ユーザー、環境変数、作業
ディレクトリ）にプログラムを実行します。コマンドを指定しなければイメージの entrypoint を
実行します。変換結果は go-linux と同じ形式です。

docker 風のサブコマンドもあります。`cslinux run [オプション] IMAGE [引数...]`（上の
オプションに加えて `--entrypoint` と `-i`。メモリは既定で 512 MiB。Ctrl-C でイメージの停止
シグナルを送り、10 秒後に SIGKILL。終了後にイメージに残ったプログラムを止める）、
`cslinux pull IMAGE...`、`cslinux save -o FILE IMAGE`、`cslinux images`、`cslinux rmi IMAGE...`。

`cslinux dockerd [-H tcp://127.0.0.1:2375|unix://PATH]` は Docker Engine API（API 1.47）を
提供します。docker コマンドや docker のライブラリ（testcontainers など）から、docker デーモン
なしでコンテナをこのプロセスのマシンとして動かせます（`DOCKER_HOST=tcp://127.0.0.1:2375 docker run --rm alpine echo hello`）。
イメージ（pull、一覧、inspect、削除）、コンテナ（create、start、attach、wait、logs、inspect、
一覧、stop、restart、kill、削除、resize）、exec、`docker cp`、ネットワークに対応します。
ライブラリでは `CsLinux.Engine.DockerDaemon.Listen(address)`（自前の接続なら `DockerEngine`）。
コンテナは既定で公開アドレスのすべてに通信できます（`EngineOptions.Network`）。ユーザー定義
ネットワーク上のコンテナ同士は名前とエイリアスで通信できます（compose のサービス）。イメージのビルド、ボリューム、イベントは未対応です。

`MachineConfig.Programs`（go-linux の `Program`）は .NET のデリゲートをゲストの
プログラムとして実行させます。指定したパスに実行ファイルが置かれ、ゲストのプロセスが
それを実行するとホストでデリゲートが動きます。`HostProgramProcess` を通じて引数、環境
変数、標準入出力、ファイル、子プロセス、パイプ、接続をそのプロセスとして（その権限で）
扱えます。ゲスト側は go-linux の `internal/hostprog/guest` ヘルパーを binfmt_misc に
登録して使い、vsock 1019 番でホストとやり取りします。

動いているマシンは `SnapshotAsync()` で保存し、`Machine.Restore(snapshot, config)` で
その時点から再開できます（go-linux の `Snapshot`/`Restore` と同じ方式）。カーネルがタスクを
止め、ホストが使用中のメモリページだけをコピーします（起動直後で約 14 MiB、約 30 ms）。
動いていたプロセスは復元したマシンでもそのまま続きます。1 つのスナップショットから何台でも
独立したマシンを復元でき、復元したマシンからもスナップショットを取れます。
`WriteTo(stream)` と `MachineSnapshot.Read(stream)` でファイルに保存できます。復元には同じ
カーネルのビルドとイメージが必要で、メモリサイズとネットワークデバイスの有無は保存時のままです。
マウントとホストプログラムは新しい設定のものに置き換わります。

`MachineConfig.Jit = GuestJit.Region`（CLI は `--jit`）で go-linux の RegionJIT 相当の
ゲスト用 JIT が有効になります。ゲストの CPU（kwemu）がよく実行されるコードを整数だけの小さな
wasm モジュールにし、ホストがそれを IL（`DynamicMethod`）にコンパイルして、.NET の JIT が
ネイティブコードにします。コンパイルしたメソッドはトランポリンなしでカーネルの関数テーブルに直接
入れます。32 ビットのゲストアドレスとメモリの後ろの 4 GiB のガード領域により予約の外に出ないので、
ほとんどのメモリアクセスは確認なしで、残りはメモリの範囲を確かめます。ループはときどきホストに
戻って止まったマシンを巻き戻せるようにしています。浮動小数点を含むものや、.NET が最適化しなくなる
大きさ（MinOpts）のものは拒否して解釈実行します。統計は `Machine.JitStats` です。NativeAOT では
動的コード生成ができないので無効です。

`MachineConfig.Jit = GuestJit.BasicBlock`（CLI は `--jit=block`）は go-linux の BasicBlockJIT
相当です。カーネルが呼ぶ kwemu の `kw_run` をホストが引き受け（wasm2cs の `--table-calls` で関数
テーブルのスロット経由にしています）、16 回実行されたゲストの arm64 の基本ブロックを 1 つずつ
`DynamicMethod` に変換します。同じページにあって分岐先・戻り先になる実行回数の多いブロックも同じ
メソッドに入れ（最大 32 ブロック・512 命令）、その間の分岐は IL の分岐、ループはメソッドの中で回ります。
よく使うゲストのレジスタは IL のローカル、それ以外はメモリに置き、フラグは読む所でだけ計算します。
ロード・ストアは 2 ウェイのソフトウェア TLB を IL の中で引き、外れたらゲストのページテーブルを引きます。変換済みの
ブロックへの分岐はジャンプキャッシュを通して末尾呼び出しで続け、コードのページへのストアはその変換を
捨てます。変換しない命令（浮動小数点、システム命令、ペアの排他アクセスなど）と例外・システムコールは
kwemu が実行します。排他ロード・ストアは、間がレジスタの計算だけで 1 つのブロックに収まるときは変換し、
それ以外は kwemu 自身のモニタで実行します。変換はプロセスをまたいで使い、フラッシュの後はページ
テーブルを引き直して確かめます。コンパイルはスレッドプールでよく使われるものから行い、できるまでは
kwemu が実行します。`CSLINUX_BBJIT_VERIFY=1` でストアのないブロックを両方で実行して比べます。

Linux x64 では、実行回数が多くなったブロックを IL ではなく x64 の機械語に直接変換し、実行可能な領域に
置きます（`Jit/Block/NativeEmitter.cs`。アセンブラは自前の `X64.cs`）。sp・x30・x0〜x3・x19・x20・x29 は
常にホストのレジスタに置き（ループはあまり使わない固定のレジスタのホストレジスタを、よく使う別の
ゲストのレジスタに借ります）、リージョン間でレジスタを受け渡さずに済むようにし、命令数の予算も
レジスタに置きます。結果は書き込み先のレジスタで直接計算し、フラグは
ホストのフラグを使い（比較と `b.cond` は `cmp` と `jcc` になります）、TLB の確認はインラインでアクセスの
アドレッシングに加算を畳み込みます。sp を使うアクセスと、ループが変えないか定数ずつ進めるベース
レジスタのアクセスは、まずそのレジスタが前に見つけたページと比べます（TLB を引く代わりに比較 1 回）。
行き先の決まった出口はそこのリージョンへ直接つなぎ（出口ごとのスロットをリンク世代で確かめ、
フラッシュで世代が進みます）、リターンなどの間接分岐は最近の行き先 2 つを覚え、それ以外は専用の
ジャンプキャッシュでつなぎます（Fibonacci ハッシュで、ページ単位で離れたコードが同じエントリを
取り合わないようにしました）。arm64 ホストと
`CSLINUX_BBJIT_NATIVE=0` では IL のバックエンドを使います（領域 JIT と同じく NativeAOT では無効です）。

`bench/CsLinux.Bench` は go-linux の `BenchmarkGuest` と同じスクリプトを、Go の `b.Loop()` と同じく
1 つのマシンで繰り返し実行します（`dotnet publish bench/CsLinux.Bench -c Release -r linux-x64` の後、
オプションなし・`--jit`・`--jit=block` で実行）。それぞれ実行が速くならなくなるまで繰り返し（.NET は
カーネルのよく使うメソッドを何秒もかけて段階的にコンパイルし直すため、プロセス生成の最初の実行は
最後の 3 倍かかります）、その後の実行の中央値を取ります。x64（4 コア）で：

| | インタプリタ | `--jit`（領域） | `--jit=block` | go-linux（arm64、README の値）RegionJIT / BasicBlockJIT |
| --- | --- | --- | --- | --- |
| シェルのループ 10 万回 | 12.2 秒 | 5.05 秒（2.4 倍） | 0.88 秒（13.9 倍） | 2.1 倍 / 12.8 倍 |
| `/proc/uptime` の読み込み 2 万回 | 3.16 秒 | 1.54 秒（2.1 倍） | 0.26 秒（12.2 倍） | |
| `seq 100000 \| sort -r` | 4.41 秒 | 2.34 秒（1.9 倍） | 0.77 秒（5.8 倍） | 1.7 倍 / 4.1 倍 |
| `dd 16M \| sha256sum` | 2.06 秒 | 0.29 秒（7.1 倍） | 0.123 秒（16.8 倍） | 6 倍 / 12 倍 |
| `dd 32M` でファイルに書き `cat`・`rm` | 14.9 ms | 13.5 ms（1.1 倍） | 13.7 ms（1.09 倍） | — / 1.1 倍 |
| `/bin/true` 300 回 | 112 ms | 221 ms（0.5 倍） | 72.7 ms（1.54 倍） | — / 1.4 倍 |

（x64 の `--jit=block` はネイティブのバックエンドです。交互に 3 回測った中央値で、このマシンでは
回ごとに 1〜2 割ほど、短いものはそれ以上ばらつきます。）基本ブロックはシェルのループ（12.8 倍に対し
13.9 倍）・sha256sum（12 倍に対し 16.8 倍）・sort・プロセス生成（1.4 倍に対し 1.54 倍。3 回それぞれでは
2.3 倍・1.6 倍・1.54 倍）で go-linux（arm64）の値を超え、ファイルは同じくらいです。プロセス生成の
大半はカーネルの仕事です。カーネルのタスクはそれぞれ専用の .NET スレッドで動き、スレッドの起動は
動き出すまで約 230 µs かかっていたため、終わったタスクのスレッドで次の新しいタスクを動かすように
しました。切り替えでは切り替え先のスレッドを、切り替え元が離れる CPU で起こします（別の空いた CPU で
起こすとここでは約 35 µs かかっていました）。カーネルがページを 1 つマップするたびに出す TLB の範囲
フラッシュも、変換のないページは調べなくなりました。これでプロセス生成はどのモードでも約 2 倍速く
なりました。変換済みコードに残る主な時間は、ページをまたいで動くベースレジスタでのロード・ストアの
ソフトウェア TLB の確認（ループの時間の 4 分の 1）で、arm64 で arm64 のコードを動かす go-linux には
要らないものです。

kwemu はプロセスの出入りに合わせて領域を作り続け（ここでは 1 回あたり数個〜20 個ほど）、.NET は
1 つに数十 ms かかります。そこで .NET のコンパイルはスレッドプールで行い、コードができるまで kwemu は
その領域を解釈実行します。プロセス生成はインタプリタの半分の速さです。領域 JIT を有効にすると kwemu が
プロセスごとにする仕事が増え、上のタスク切り替えの改善ではそこは変わらないためです。go-linux の値は README のもので、go-linux の JIT は arm64 でしか動かないため
ここでは測っていません。こちらは IL なので x64 と arm64 のどちらのホストでも動きます。

性能を出すには `dotnet publish`（ReadyToRun）を使ってください。エミュレータの命令
デコード関数は巨大で、JIT はサイズ上限を超えたメソッドを最適化なし（MinOpts）で
コンパイルします。ReadyToRun なら事前コンパイル時に完全に最適化されます。この
構成では go-linux より速く動きます（上の表を参照）。

### go-linux との対比

機能対比表と実装対比表を [docs/comparison](docs/comparison/README.md) に置いています。実装を進めるたびに更新します。
