# go-linux and cs-linux: features

What each can do. How each does it is in [go-linux-cs-linux-implementation.md](go-linux-cs-linux-implementation.md). The versions compared and the symbols are in the [README](README.md).

## Starting and driving a machine

| Feature | go-linux | cs-linux | Notes |
| --- | --- | --- | --- |
| Booting and stopping the kernel | ✅ `linux.New` / `Close` | ✅ `Machine` / `RunAsync` / `Dispose` | unkernel v0.3.0-261207-8a09fc1 (go-linux) and v0.3.0-261211-8c60aa6 (cs-linux, since LinuxWasm2Cs 0.11.0) |
| Default system | BusyBox initramfs | BusyBox initramfs | |
| Memory size | ✅ `Limits.MemoryBytes` (256 MiB by default) | ✅ `MachineConfig.MemoryBytes` (256 MiB by default) | |
| Several guest CPUs | ― one CPU | ✅ `MachineConfig.Cpus` / `--cpus` (up to 16): unkernel's SMP kernel, an instance per CPU; `--jit=block` translates on every CPU, the CPUs sharing one code arena | |
| Giving freed guest memory back | ― | ✅ `TrimMemoryAsync`, `MachineConfig.TrimInterval` / `--trim` (the pages free at a park point are discarded) | |
| Kernel command line | ✅ (CLI `console -append`) | ✅ `Cmdline` / `--cmdline` | |
| Replacing the initramfs | ― | ✅ `Initrd` / `--initrd` | |
| Interactive console | ✅ `golinux console` | ✅ `cslinux` (raw terminal; Ctrl-] stops it) | |
| Running commands | ✅ `Exec`, an os/exec-like `Command` (pipes, signals, pty, exit codes) | ✅ `ExecAsync`, `StartProcessAsync` (stdin/stdout/stderr streams, exit codes, a pty with `Terminal`, `Resize`); CLI `-c`, `--`, `-t` | |
| Exec timeout and output limit | ✅ `Limits` | ✅ `MachineConfig.ExecTimeout`, `MaxExecOutputBytes`, `CancellationToken` | |
| Environment, working directory, user | ✅ `Process`, also per command | ✅ `GuestCommand`'s `Env` / `Dir` / `User`; CLI `-e` / `-w` / `-u` | |
| Sending signals | ✅ | ✅ `GuestProcess.Signal` | |
| Deterministic runs, record and replay | ― | ✅ `MachineConfig.Deterministic`, `DeterministicRecord`, `DeterministicReplay`; CLI `--deterministic`, `--record <file>`, `--replay <file>`: virtual time, seeded randomness, host events (network frames, console and display input) only at the guest's idles, one CPU at a time; a recording replays instruction for instruction, on several CPUs too | |
| Guest user code in the host's hypervisor | ― (no hypervisor by design) | ✅ opt-in `MachineConfig.Hypervisor` / `--hypervisor` on Apple silicon: the guest's user code runs unchanged at EL0 of a Hypervisor.framework vCPU, the kernel stays in wasm (up to 15 CPUs; needs the hypervisor entitlement, which the release's osx-arm64 binary has) | |

## Files and disks

| Feature | go-linux | cs-linux |
| --- | --- | --- |
| Block devices | ✅ up to 16, from `/dev/wda` | ✅ `Disks`, `--disk` / `--disk-ro` |
| A persistent data disk | ― | ✅ `Disk.Data(path)`, CLI `--data <file>`: an ext4 disk labelled `kwdata` made on first use from the kernel's template (4 GiB, sparse); a distribution booted with it keeps what apt or apk installed there |
| Named volumes | ― (not in its Docker Engine API) | ✅ `MachineConfig.Volumes`, CLI `-v NAME:PATH` (or a `.img` file), `docker volume`, compose `volumes:`. See [volumes.md](../volumes.md) |
| Distribution images (erofs/ext4 labelled kwroot) | ✅ `Image`, `OpenImageFile` | ✅ `MachineConfig.Image = DistroImage.Open(path)`, CLI `--distro`. Mounts, host programs and snapshots work in it. `Image` is a `MachineImage` (the base of `DistroImage` and `OciImage`) |
| API for the guest's files | ✅ `vm.FS(ctx)` (a writable `io/fs.FS`) | ✅ async methods of `Machine` (`StatAsync`, `ReadDirectoryAsync`, `ReadLinkAsync`, `ReadFileAsync`/`WriteFileAsync`, `CreateDirectoryAsync`, `DeleteAsync`, `MoveAsync`, `CreateSymbolicLinkAsync`/`CreateHardLinkAsync`, `SetModeAsync`, `SetOwnerAsync`, `SetTimesAsync`, `ExistsAsync`). No open files as with `io/fs.FS`, and times are in seconds |
| Copying with tar | ✅ `CopyTo` / `CopyFrom` | ✅ `CopyToAsync` / `CopyFromAsync`, CLI `--put` / `--get` |
| Mounting host directories | ✅ `Mount`, `OpenHostDir` (9P, confined by `os.Root`); any `io/fs.FS` can be mounted too | ✅ `MachineConfig.Mounts` (`Mount(hostPath, guestPath, readOnly)`), CLI `-v <host>:<guest>[:ro]`. 9P, confined by walking paths one component at a time and never through a symlink. Host directories only (nothing like an `io/fs.FS`) |
| Host functions as guest programs | ✅ `Program` (`Process` gives the guest's files, child processes, pipes, `Dial`; `Limits.MaxHostPrograms`) | ✅ `MachineConfig.Programs` (`HostProgram(path, async (process, ct) => exitCode)`). `HostProgramProcess` gives arguments, environment, stdin/stdout/stderr (`Stream`), file operations, directory listings, `CreatePipeAsync`, `StartAsync` (child processes, `WaitAsync`/`SignalAsync`), `DialAsync`. `MaxHostPrograms` (32 by default). The guest end is go-linux's helper, as it is. On restore, the saved programs are removed and the new config's put in place |

## Containers and OCI

| Feature | go-linux | cs-linux |
| --- | --- | --- |
| Loading and caching OCI images | ✅ `oci.Load` (an OCI image layout directory or tar, a `docker save` tar), `oci.Open`/`List`/`Remove`, `Image.WriteTo` / `oci.Read` | ✅ `OciImage.Load` (the same 3 forms), `Open`/`List`/`Remove`, `WriteTo` / `Read`; CLI `--image`. gzip and zstd layers. The converted form is go-linux's (the EROFS contents match byte for byte but for the build time, and the trailing config has the same form), so each opens the other's. linux/arm64 only |
| Images from a local Docker or Podman | 🟡 `oci.Load` takes what `docker save` writes (its counterpart of `docker load`); nothing reads a daemon's images directly | ✅ `cslinux pull --from docker\|podman\|unix://…` reads an image from the daemon's socket; `cslinux load` (`-i` or stdin) and the Engine API's `/images/load` (`docker load`) take `docker save`, `podman save` and OCI archives |
| Pulling OCI images | ✅ `oci.Pull` (registries, token auth, user name and password; since `#20` a reference with both a tag and a digest is pulled by its digest, as docker pull does), `Open`/`Find`/`Remove` by reference | ✅ `OciImage.PullAsync` (the same, `name:tag@digest` by its digest too; `OciOptions.Username`/`Password`/`HttpClient`), `Open`/`Remove` by reference, ID or ID prefix, `References` in `List`. The CLI's `--image` takes references too, pulling what is not cached (`CSLINUX_REGISTRY_USER`/`PASSWORD`) |
| Running programs in an image | ✅ `OCIImage` in `Config.Image`: user, environment and working directory follow the image, with a PID namespace and an init (like `docker run --init`). FS, copies, mounts and Programs work in the image's root | ✅ `MachineConfig.Image`: the same; `GuestCommand`'s `User`/`Dir`/`Env` override. The file API, `--put`/`--get`, mounts and host programs work in the image's root too. `KillImageProgramsAsync` ends the programs left |
| Running the image's entrypoint | ✅ `Entrypoint` | ✅ `EntrypointCommand(args)` (Cmd when no arguments); the CLI runs it when given `--image` alone |
| Health checks and waits | ✅ `WaitFor` / `WaitHealthy` | ✅ `WaitForAsync` (waits until a guest port takes connections), `WaitHealthyAsync` (runs the image's `CMD`/`CMD-SHELL` every 50 ms until it succeeds) |
| Docker Engine API server | ✅ the `engine` package, `golinux dockerd` | ✅ `CsLinux.Engine` (`DockerEngine`, `DockerDaemon.Listen`), `cslinux dockerd` (TCP and unix sockets). The same range of the same API 1.47 (images, containers, attach, exec, `docker cp`, networks). Containers on a user-defined network reach each other by name and alias. UDP ports can be published too |
| docker-like CLI | ✅ `golinux run/pull/save/images/rmi` | ✅ `cslinux run/pull/save/images/rmi` (`run` takes `-p -v -e -w -u -m --allow --entrypoint -t -i`, 512 MiB by default; Ctrl-C sends the image's stop signal, and KILL 10 seconds later; the programs left are stopped at the end). The older option form still works |

## Network

| Feature | go-linux | cs-linux |
| --- | --- | --- |
| Outbound traffic from the guest | ✅ user-mode TCP/IP, controlled by an allow list | ✅ the same (`MachineConfig.Network`'s `Allow`/`Deny`/`Permit`; CLI `--allow`/`--deny`/`--allow-private-ip`). There is also the `Connect` hook (`NetworkConfig.Connect`: the host's end of an allowed TCP connection or UDP flow becomes a `Stream` to another destination or to a server in this process) |
| Connecting to a guest port | ✅ `vm.Dial` (works without a network) | ✅ `DialAsync` (tcp, unix, udp; works without a network). For udp each `Write` is one datagram and each `Read` one datagram (`IsDatagram`). unix is untested (the guest has no unix-socket server; the same for go-linux) |
| Publishing ports | ✅ `vm.Publish`, CLI `-p` | ✅ `Publish("tcp"|"udp", ...)`, CLI `-p HOST:GUEST[/udp]`. For udp each sender is one flow, forgotten after a minute without traffic |
| Networks of several machines | ✅ `linux.Network` | ✅ `MachineNetwork` (`NetworkConfig.Join`/`Name`/`Aliases`/`Disconnected`). TCP by name and alias, servers of this process with `Listen`, `DialAsync`, `Connect`/`Disconnect`. The guest's host name is its name on the network |
| vsock | ✅ `Dial`, listening on the host | ✅ `DialVsockAsync`, `ListenVsock` |

## Display, sound and video

| Feature | go-linux | cs-linux |
| --- | --- | --- |
| A display | ― | ✅ `MachineConfig.Display`, CLI `--display`: the guest's framebuffer and evdev keyboard, mouse and tablet, shown by a web page cslinux serves. `--display=window` (`Wayland`, `Shm`) gives each Wayland app a window of its own in the page. See [display.md](../display.md) |
| GPU and GL | ― | ✅ `--gpu` (a virtio-gpu with KMS), `--gl` (the guest's GL run on the page's WebGL2 through virglrenderer compiled to wasm) |
| Video decoding | ― | ✅ `--va`: VA-API (VP9, H.264, AV1) decoded by the page's WebCodecs. Chromium plays YouTube to the end |
| Sound | ― | ✅ `MachineConfig.Sound`, `--sound`: an ALSA card played by the page |

## Snapshots and performance

| Feature | go-linux | cs-linux |
| --- | --- | --- |
| Snapshots and restore | ✅ (restore in 2–3 ms) | ✅ `Machine.SnapshotAsync()` → `MachineSnapshot` (`WriteTo`/`Read` keep it in a file), `Machine.Restore(snapshot, config)`. The processes that were running go on. One snapshot restores into any number of machines, and a restored machine takes snapshots too. Machines of several CPUs too (restored with the snapshot's CPU count). Needs the same kernel build and image. Saving takes about 30 ms (14 MiB of pages in use right after boot); from restore to the first command's answer about 60 ms (on the JIT) |
| Guest JIT | ✅ RegionJIT (2.1–6×), BasicBlockJIT (4–13×); arm64 Linux/macOS only. Since `#26` BasicBlockJIT also translates scalar floating point, FPCR/FPSR access and exclusives, and its blocks go on past conditional branches (sort 42% faster than before) | ✅ both, on x64 and arm64 alike. Under Native AOT, BasicBlockJIT on Linux and Windows x64 and Linux, Windows and macOS arm64 (machine code; on Linux x64: loop 14.5×, `/proc/uptime` 12.6×, sort 6.7×, sha256sum 19.8×, files 1.06×, process spawning 1.43×), RegionJIT off. RegionJIT: `MachineConfig.Jit = GuestJit.Region` (CLI `--jit`), compiling the wasm kwemu emits to IL (`DynamicMethod`), which .NET's JIT makes native. BasicBlockJIT: `GuestJit.BasicBlock` (CLI `--jit=block`), translating the guest's arm64 basic blocks one by one. Measured with the same scripts as go-linux's `BenchmarkGuest`, each repeated until its runs stop getting faster (x64, 4 cores, `bench/CsLinux.Bench`, medians of three interleaved rounds; the long workloads repeat within 2–5%, the short ones vary more with this VM's memory latency): RegionJIT runs a shell loop 3.0×, sort 2.6× and sha256sum 8.1× as fast, at or above go-linux's RegionJIT figures (arm64), and files 1.03×, process spawning 0.72×. BasicBlock emits machine code directly on x64 and arm64 hosts (IL where neither back end runs; hosts in [compatibility.md](../compatibility.md#hosts)): loop 14.3×, `/proc/uptime` 12.9×, sort 7.0×, sha256sum 19.8×, files 1.09×, process spawning 1.95×. It reaches go-linux's BasicBlockJIT (12.8 / 4.1 / 12 / 1.1 / 1.4×) for the loop, sha256sum, sort and process spawning, and about matches it for files. Statistics in `Machine.JitStats` |
| The CLI's default | the interpreter (JITs opt-in) | `--jit=block` since #128 (the library's default is still off); each CPU's first 30 million instructions are interpreted so that short commands do not pay for translation |
| One Exec | 0.9 ms, per its README | about 4 ms (`true` 20 times on a running machine) |
| Boot time (to a ready shell) | about 23 ms, per its README (measured with snapshots) | about 0.1–1 s (with or without ahead-of-time compilation) |
| Guest speed (no JIT, same kernel) | shell loop 2.5 s, `dd 8M \| sha256sum` 1.3 s | 2.2 s / 1.0 s with ReadyToRun, 3.5 s / 1.8 s on the JIT alone (3.8 s / 1.2 s with an outlined kernel) |

## Examples

| Example | go-linux | cs-linux |
| --- | --- | --- |
| Apps a model writes, served serverless | ✅ `examples/serverless-container-runtime` (`#20`): a chat where a coding model (go-llama) writes Next.js apps, each in a machine of its own that is restored from a snapshot per request, closed when idle, and snapshotted before every unsafe request is answered | ― no counterpart. `samples/` has a C#/Go playground and an ASP.NET Core app with Valkey and PostgreSQL |

## Platforms and tests

| Item | go-linux | cs-linux |
| --- | --- | --- |
| Supported in full | Linux, macOS (amd64, arm64) | Linux x64 and arm64, Windows x64 and arm64, macOS arm64 (block JIT in machine code on each; see [compatibility.md](../compatibility.md#hosts)) |
| Supported in part | Windows (no guard pages, no JIT) | macOS x64 (the block JIT interprets under NativeAOT); Windows host directories have no Linux permissions |
| Tests | unit tests per package, benchmarks, CI on 3 OSes, coverage of 90% or more | `dotnet test` on Linux x64; NativeAOT with `--jit=block` on Linux arm64, Windows x64 and arm64; smoke tests of all 6 release binaries (`scripts/smoke-test.sh`); daily guest compat runs (CPython, Node.js, Rust, the .NET SDK in Debian, x64 and arm64) and weekly dotnet/runtime builds |
