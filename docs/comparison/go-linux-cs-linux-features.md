# go-linux and cs-linux: features

What each can do. How each does it is in [go-linux-cs-linux-implementation.md](go-linux-cs-linux-implementation.md). The versions compared and the symbols are in the [README](README.md).

## Starting and driving a machine

| Feature | go-linux | cs-linux | Notes |
| --- | --- | --- | --- |
| Booting and stopping the kernel | ✅ `linux.New` / `Close` | ✅ `Machine` / `RunAsync` / `Dispose` | go-linux: linuxwasm2go v0.4.0's SMP kernel (wasm64, built from source); cs-linux: v0.3.0-261211-8c60aa6's kernel built from source as wasm64 by linuxwasm2cs (since LinuxWasm2Cs 0.20.0, #271) |
| Default system | BusyBox initramfs | BusyBox initramfs | |
| Memory size | ✅ `Limits.MemoryBytes` (256 MiB by default; up to 64 GiB with linuxwasm2go's wasm64 kernel, `#31`; less than 2 GiB on a 32-bit host) | ✅ `MachineConfig.MemoryBytes` (256 MiB by default, up to 64 GiB: LinuxWasm2Cs 0.20.0's wasm64 kernel) | |
| Several guest CPUs | ✅ `CPU.Count` (up to 16, `#34`): unkernel's SMP kernel, which a machine of one CPU runs too; BasicBlockJIT translates on every CPU (RegionJIT is off beside it) | ✅ `MachineConfig.Cpus` / `--cpus` (up to 16): unkernel's SMP kernel, an instance per CPU; `--jit=block` translates on every CPU, the CPUs sharing one code arena | |
| Limiting the processor time | ✅ `Limits.CPUs`, `golinux run --cpus 1.5`, `docker run --cpus` (`#38`): the CPUs' threads are charged for their time, and a guest that has used more than it may is stopped at its next entry to user code | ✅ `MachineConfig.CpuLimit`, `cslinux --cpus 1.5`, `docker run --cpus` (#375): held the same way; the threads that translate the guest's code and direct execution's processes are charged too. `--cpus 2` stays two CPUs without a limit | |
| Giving freed guest memory back | ― | ✅ `TrimMemoryAsync`, `MachineConfig.TrimInterval` / `--trim` (the pages free at a park point are discarded) | |
| Starting from a boot template | ― (each `linux.New` boots; snapshots are the app's) | ✅ by default in the library and the CLI (#244): the first machine of a kind boots and is saved once its base system is up, later ones resume it copy-on-write (#247). `new Machine()` to the first `ExecAsync` result about 13 ms with NativeAOT (80 ms when it boots; go-linux 68 ms); machines of several CPUs too (#387): `cslinux --cpus 4 -- true` 72 ms instead of 274 ms; `CSLINUX_TEMPLATE=0` boots each time | |
| Kernel command line | ✅ (CLI `console -append`) | ✅ `Cmdline` / `--cmdline` | |
| Replacing the initramfs | ― | ✅ `Initrd` / `--initrd` | |
| Interactive console | ✅ `golinux console` | ✅ `cslinux` (raw terminal; Ctrl-] stops it) | |
| Running commands | ✅ `Exec`, an os/exec-like `Command` (pipes, signals, pty, exit codes) | ✅ `ExecAsync`, `StartProcessAsync` (stdin/stdout/stderr streams, exit codes, a pty with `Terminal`, `Resize`); CLI `-c`, `--`, `-t` | |
| Exec timeout and output limit | ✅ `Limits` | ✅ `MachineConfig.ExecTimeout`, `MaxExecOutputBytes`, `CancellationToken` | |
| Environment, working directory, user | ✅ `Process`, also per command | ✅ `GuestCommand`'s `Env` / `Dir` / `User`; CLI `-e` / `-w` / `-u` | |
| Sending signals | ✅ | ✅ `GuestProcess.Signal` | |
| Deterministic runs, record and replay | ― | ✅ `MachineConfig.Deterministic`, `DeterministicRecord`, `DeterministicReplay`; CLI `--deterministic`, `--record <file>`, `--replay <file>`: virtual time, seeded randomness, host events (network frames, console and display input) only at the guest's idles, one CPU at a time; a recording replays instruction for instruction, on several CPUs too | |
| Guest user code in the host's hypervisor | ― (no hypervisor by design) | ✅ opt-in `MachineConfig.Hypervisor` / `--hypervisor` on arm64 hosts: the guest's user code runs unchanged at EL0 of a Hypervisor.framework (macOS) or KVM (Linux, `/dev/kvm`) vCPU, the kernel stays in wasm (up to 15 CPUs; on macOS it needs the hypervisor entitlement, which the release's osx-arm64 binary has) | |
| Guest user code in host processes | ― | 🟡 opt-in `--direct` / `MachineConfig.DirectExecution` on arm64 Linux hosts (6.12 or later, 4 KiB pages; #391), without `/dev/kvm` (#345, with `--cpus` #358): a long-running program's code runs unchanged on the host's CPU, in a host process per address space that has the guest's pages mapped and little else; with the block JIT on, new programs start on the JIT and move once they compute for long (#364, #366). See [speed.md](../speed.md) | |
| The engine in a process of its own | ― | ✅ `MachineConfig.Sandbox` / `--sandbox` on Linux x64 and arm64 (#339), the default of `cslinux run` there (#367; `--sandbox=none` turns it off), opt-in for the other commands and the library: the kernel, the guest's CPUs with their JIT and the guest's memory run in a process that Landlock and seccomp keep from files, the network and other programs; where that cannot be set up, a machine asked to have it does not start, and `cslinux run` by default says why and runs without it. Not with `Display`, `Sound`, `Gpu`, `Shm`, `Wayland`, `Hypervisor` or `Deterministic`; with `CSLINUX_DIRECT=1` since #382. See [sandbox.md](../sandbox.md) | |

## Files and disks

| Feature | go-linux | cs-linux |
| --- | --- | --- |
| Block devices | ✅ up to 16, from `/dev/wda` | ✅ `Disks`, `--disk` / `--disk-ro` |
| A persistent data disk | ― | ✅ `Disk.Data(path)`, CLI `--data <file>`: an ext4 disk labelled `kwdata` made on first use from the kernel's template (4 GiB, sparse); a distribution booted with it keeps what apt or apk installed there |
| Named volumes | ― (not in its Docker Engine API) | ✅ `MachineConfig.Volumes`, CLI `-v NAME:PATH` (or a `.img` file), `docker volume`, compose `volumes:`. See [volumes.md](../volumes.md) |
| Distribution images (erofs/ext4 labelled kwroot) | ✅ `Image`, `OpenImageFile` | ✅ `MachineConfig.Image = DistroImage.Open(path)`, CLI `--distro`. Mounts, host programs and snapshots work in it. `Image` is a `MachineImage` (the base of `DistroImage` and `OciImage`) |
| API for the guest's files | ✅ `vm.FS(ctx)` (a writable `io/fs.FS`) | ✅ async methods of `Machine` (`StatAsync`, `ReadDirectoryAsync`, `ReadLinkAsync`, `ReadFileAsync`/`WriteFileAsync`, `CreateDirectoryAsync`, `DeleteAsync`, `MoveAsync`, `CreateSymbolicLinkAsync`/`CreateHardLinkAsync`, `SetModeAsync`, `SetOwnerAsync`, `SetTimesAsync`, `ExistsAsync`). No open files as with `io/fs.FS`, and times are in seconds |
| Copying with tar | ✅ `CopyTo` / `CopyFrom` | ✅ `CopyToAsync` / `CopyFromAsync`, CLI `--put` / `--get` |
| Mounting host directories | ✅ `Mount`, `OpenHostDir` (9P, confined by `os.Root`); any `io/fs.FS` can be mounted too | ✅ `MachineConfig.Mounts` (`Mount(hostPath, guestPath, readOnly)`), CLI `-v <host>:<guest>[:ro]`. 9P, confined by walking paths one component at a time from an open handle of the shared directory, never through a symlink (Linux #343, macOS #351, Windows #368). Host directories only (nothing like an `io/fs.FS`). A change made on the host reaches the guest's inotify, and a file shows the guest user who made it |
| Host functions as guest programs | ✅ `Program` (`Process` gives the guest's files, child processes, pipes, `Dial`; `Limits.MaxHostPrograms`) | ✅ `MachineConfig.Programs` (`HostProgram(path, async (process, ct) => exitCode)`). `HostProgramProcess` gives arguments, environment, stdin/stdout/stderr (`Stream`), file operations, directory listings, `CreatePipeAsync`, `StartAsync` (child processes, `WaitAsync`/`SignalAsync`), `DialAsync`. `MaxHostPrograms` (32 by default). The guest end is go-linux's helper, built from its source with a small patch (#341). On restore, the saved programs are removed and the new config's put in place |

## Containers and OCI

| Feature | go-linux | cs-linux |
| --- | --- | --- |
| Loading and caching OCI images | ✅ `oci.Load` (an OCI image layout directory or tar, a `docker save` tar), `oci.Open`/`List`/`Remove`, `Image.WriteTo` / `oci.Read` | ✅ `OciImage.Load` (the same 3 forms), `Open`/`List`/`Remove`, `WriteTo` / `Read`; CLI `--image`. gzip and zstd layers. The converted form is go-linux's (the EROFS contents match byte for byte but for the build time, and the trailing config has the same form), so each opens the other's. linux/arm64 only; go-linux also takes linux/amd64 images since `#45` |
| linux/amd64 images | ✅ `#45`: the arm64 variant where an image has one, else the amd64 one; `oci.Options.Platform`, `golinux run\|pull\|save -platform`, the Engine API's `platform`; `ImageConfig.Architecture`. BasicBlockJIT translates amd64 programs too since `#47`, on x64 and arm64 hosts (32-bit programs, x87 and a few rare instructions stay with kwemu; RegionJIT takes arm64 code only), and on an arm64 host one CPU of a machine at a time runs them | ❌ `ImagePlatformException`: an image needs a linux/arm64 variant |
| Images from a local Docker or Podman | 🟡 `oci.Load` takes what `docker save` writes (its counterpart of `docker load`); nothing reads a daemon's images directly | ✅ `cslinux pull --from docker\|podman\|unix://…` reads an image from the daemon's socket; `cslinux load` (`-i` or stdin) and the Engine API's `/images/load` (`docker load`) take `docker save`, `podman save` and OCI archives |
| Pulling OCI images | ✅ `oci.Pull` (registries, token auth, user name and password; since `#20` a reference with both a tag and a digest is pulled by its digest, as docker pull does), `Open`/`Find`/`Remove` by reference | ✅ `OciImage.PullAsync` (the same, `name:tag@digest` by its digest too; `OciOptions.Username`/`Password`/`HttpClient`), `Open`/`Remove` by reference, ID or ID prefix, `References` in `List`. The CLI's `--image` takes references too, pulling what is not cached (`CSLINUX_REGISTRY_USER`/`PASSWORD`) |
| Running programs in an image | ✅ `OCIImage` in `Config.Image`: user, environment and working directory follow the image, with a PID namespace and an init (like `docker run --init`). FS, copies, mounts and Programs work in the image's root | ✅ `MachineConfig.Image`: the same; `GuestCommand`'s `User`/`Dir`/`Env` override. The file API, `--put`/`--get`, mounts and host programs work in the image's root too. `KillImageProgramsAsync` ends the programs left. `GuestCommand.AsInit` (`run --as-init`, `docker run --init=false`) makes a program process 1 of the root, for an image's own init |
| Android as a guest | ― not documented | 🟡 Android 14 from an arm64 container image (redroid) boots to its home screen with `--as-init --cpus 2` or more (#353): adb, APKs, network, WebView, and touch and typing on the display's page; slow, no sound. See [android.md](../android.md) |
| Running the image's entrypoint | ✅ `Entrypoint` | ✅ `EntrypointCommand(args)` (Cmd when no arguments); the CLI runs it when given `--image` alone |
| Health checks and waits | ✅ `WaitFor` / `WaitHealthy` | ✅ `WaitForAsync` (waits until a guest port takes connections), `WaitHealthyAsync` (runs the image's `CMD`/`CMD-SHELL` every 50 ms until it succeeds) |
| Docker Engine API server | ✅ the `engine` package, `golinux dockerd` | ✅ `CsLinux.Engine` (`DockerEngine`, `DockerDaemon.Listen`), `cslinux dockerd` (TCP and unix sockets). The same range of the same API 1.47 (images, containers, attach, exec, `docker cp`, networks). Containers on a user-defined network reach each other by name and alias. UDP ports can be published too |
| docker-like CLI | ✅ `golinux run/pull/save/images/rmi`; `save` replaces its file only once the new one is complete (`#18`) | ✅ `cslinux run/pull/save/images/rmi` (`run` takes `-p -v -e -w -u -m --allow --entrypoint -t -i`, 512 MiB by default; Ctrl-C sends the image's stop signal, and KILL 10 seconds later; the programs left are stopped at the end); `save` replaces its file only once the new one is complete too. The older option form still works |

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
| A VNC server of the guest on the display | ― | ✅ `MachineConfig.DisplayVncPort`, `--display-vnc <port>` (#342): the display's page shows the picture of a VNC server without a password in the guest (Xvnc, wayvnc, Android) and sends it keys and pointer; no published port or guest network needed |
| GPU and GL | ― | ✅ `--gpu` (a virtio-gpu with KMS), `--gl` (the guest's GL run on the page's WebGL2 through virglrenderer compiled to wasm) |
| Video decoding | ― | ✅ `--va`: VA-API (VP9, H.264, AV1) decoded by the page's WebCodecs. Chromium plays YouTube to the end |
| Sound | ― | ✅ `MachineConfig.Sound`, `--sound`: an ALSA card played by the page |

## Snapshots and performance

| Feature | go-linux | cs-linux |
| --- | --- | --- |
| Snapshots and restore | ✅ (restore in 2–3 ms). Machines restored from one snapshot share its memory copy-on-write: the first restore writes it to a file that each maps (`#31`; Windows copies) | ✅ `Machine.SnapshotAsync()` → `MachineSnapshot` (`WriteTo`/`Read` keep it in a file), `Machine.Restore(snapshot, config)`. From a snapshot's second restore on, its pages are a file that each restored machine maps copy-on-write, so they share the pages none has written (Linux and macOS; the `Restore` call drops from about 9 ms to under 1 ms; elsewhere, and for the first restore, the pages are copied). The processes that were running go on. One snapshot restores into any number of machines, and a restored machine takes snapshots too. Machines of several CPUs too (restored with the snapshot's CPU count). Needs the same kernel build and image. Saving takes about 30 ms (14 MiB of pages in use right after boot); from restore to the first command's answer about 20 to 25 ms (on the JIT; the `Restore` call itself about 11 ms). The CLI saves one to a file with `--save-snapshot FILE` once its command exits and continues it in another process with `--restore FILE` (go-linux's CLI has neither) |
| Guest JIT | ✅ RegionJIT (arm64 Linux and macOS hosts) and BasicBlockJIT (x64 and arm64 Linux and macOS hosts since v0.3.0, `#39`), CLI `golinux run -jit`. BasicBlockJIT translates nearly every instruction kwemu runs, reads of CNTVCT_EL0 too (`#42`), translates the code of linux/amd64 images as well (`#47`), and keeps FPSR's exception flags; `CPU.CodeMemoryBytes` bounds the memory of its translations and, since v0.4.1, of the copies of the pages they were made from (256 MiB by default for each guest CPU), dropping the oldest 32 MiB when full | ✅ RegionJIT (`--jit`, IL; not under NativeAOT) and BasicBlockJIT (`--jit=block`, x64 and arm64 machine code), which reads CNTVCT_EL0 itself (#413) and keeps FPSR's exception flags (on x64 hosts since #414). `MachineConfig.JitCodeBytes` (`--jit-memory`) bounds the memory of its translations (1 GiB by default for the machine), dropping all of them when full. Numbers: [speed.md](speed.md); details: [docs/speed.md](../speed.md#the-jits) |
| The CLI's default | the interpreter (JITs opt-in) | `--jit=block` since #128 (the library's default is still off); each CPU's first 5 million instructions are interpreted so that short commands do not pay for translation |
| Interpreter for `--jit=none` | kwemu | CLI: an interpreter of cs-linux's own (#306) by default since #355, which makes no code; kwemu with `CSLINUX_INTERP=kwemu`, `--cpus` 2 or more, or `--deterministic`. Library: kwemu; `CSLINUX_INTERP=decoded` turns cs-linux's own on. See [speed.md](../speed.md#the-decoded-form-interpreter) |
| One Exec | 0.9 ms, per its README | about 4 ms (`true` 20 times on a running machine) |
| Boot time (to a ready shell) | about 23 ms, per its README (measured with snapshots) | about 0.1–1 s (with or without ahead-of-time compilation) |
| Guest speed (no JIT, same kernel) | shell loop 2.5 s, `dd 8M \| sha256sum` 1.3 s | 2.2 s / 1.0 s with ReadyToRun, 3.5 s / 1.8 s on the JIT alone (3.8 s / 1.2 s with an outlined kernel) |

## Examples

| Example | go-linux | cs-linux |
| --- | --- | --- |
| Apps a model writes, served serverless | ✅ `examples/serverless-container-runtime` (`#20`): a chat where a coding model (go-llama) writes Next.js apps, each in a machine of its own that is restored from a snapshot per request, closed when idle, and snapshotted before every unsafe request is answered | ― no counterpart of the model-written apps. `samples/LambdaWebFunction` (#249) serves an OCI image (Apache httpd) from AWS Lambda Web Functions, one machine per function process; `samples/` also has a C#/Go playground and an ASP.NET Core app with Valkey and PostgreSQL |

## Platforms and tests

| Item | go-linux | cs-linux |
| --- | --- | --- |
| Supported in full | Linux, macOS (amd64, arm64) | Linux x64 and arm64, Windows x64 and arm64, macOS arm64 (block JIT in machine code on each; see [compatibility.md](../compatibility.md#hosts)) |
| Supported in part | Windows (no guard pages, no JIT) | macOS x64 (the block JIT interprets under NativeAOT); Windows host directories have no Linux permissions |
| Asking what works on this host | ― not documented | ✅ `cslinux info`, `HostFeatures.CheckAll()` / `Check(kind)` (#373): each feature that depends on the host or needs a permission, whether it can be used here and, if not, why |
| Tests | unit tests per package, benchmarks, CI on 3 OSes, coverage of 90% or more | `dotnet test` on Linux x64 (also with the decoded-form interpreter and with the engine in a process of its own) and Windows x64 (#350), with go-linux's tests ported package by package (#243, #254, #255); the JIT, SMP, sandbox and direct-execution tests on Linux arm64 (#338, #339, #345); the host directory tests on macOS and Windows arm64 too (#351); fuzzing of the host's readers and of the guest's system calls, daily with new seeds (#299); NativeAOT with `--jit=block` on Linux arm64, Windows x64 and arm64; the Lambda sample on x64 and arm64; smoke tests of all 6 release binaries (`scripts/smoke-test.sh`); a performance regression check against the base on PRs and nightly (JIT and NativeAOT, linux-x64 and arm64, Lambda cold start; #282); daily guest compat runs (CPython, Node.js, Rust, the .NET SDK in Debian, and since #353 Android with an APK, x64 and arm64) and weekly dotnet/runtime builds with its library tests (x64 and arm64, #256, #269) |
