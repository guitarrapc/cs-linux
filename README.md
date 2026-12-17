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

## Features

- **A real Linux kernel in your process.** A library call starts a
  machine: pure .NET, no native library, no daemon, no root, no KVM or
  hypervisor. Each machine has its own kernel, processes, file systems
  and network stack.
- **Secure by default.** A machine's default `MachineConfig` reaches
  nothing of the host. Every file system, network destination and host
  program is granted from C#: network rules are judged on the host for
  each connection, a name resolves only when a rule allows it, a host
  directory cannot be left through `..` or a symbolic link, and the
  guest's memory lies in a guarded reservation of its own.
- **JIT.** Two opt-in JITs compile the guest's code: `GuestJit.BasicBlock`
  translates each hot basic block (a shell loop 13.9 times as fast,
  `sha256sum` 16.8 times, process spawning 1.54 times, straight to x64
  machine code on x64 (Linux, Windows) and arm64 (Linux, Windows, macOS) hosts), and `GuestJit.Region` compiles regions of hot code
  through WebAssembly and IL (2.8 and 6.8 times). Both run on x64 and
  arm64 hosts.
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
| Workload's processor | emulated arm64, on any host's processor (JIT opt-in, x64 and arm64 hosts) | native | native | native |
| Images | OCI, linux/arm64 | OCI | OCI | a root file system image |

The price of cs-linux is speed: the guest's processor is emulated, so
programs compute many times slower than on the host (see Speed).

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
| `--init` | always: a small init is the first process |
| `-t` | `GuestCommand.Terminal`, `GuestProcess.Resize` |
| `docker cp` | `vm.CopyToAsync`, `vm.CopyFromAsync` (tar archives), or `WriteFileAsync`/`ReadFileAsync` |
| `docker logs` | `GuestProcess.Stdout`, `GuestProcess.Stderr` |
| `docker stop` | `GuestProcess.Signal`, `vm.KillImageProgramsAsync` |
| health check | `vm.WaitHealthyAsync()` |
| `docker commit`, checkpoint | `vm.SnapshotAsync`, `Machine.Restore` |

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
  processor: the kernel runs its programs on kwemu, a 64-bit ARM
  processor emulated in the kernel.
- The processor is emulated, so programs run many times slower than on
  the host (see Speed).
- The image's program is not process 1: an init is, as with
  `docker run --init`.
- There is no `docker build`.

### From the command line

`cslinux` runs a machine, a command or an image. Each
[release](https://github.com/guitarrapc/cs-linux/releases) has it built
for Linux and macOS on amd64 and arm64 (and Windows, experimental, as a
zip), one native binary (NativeAOT) in an archive with the licenses and notices of what it carries
([THIRD-PARTY.md](THIRD-PARTY.md)); or build it as in
[Requirements](#requirements). `cslinux version` tells which it is.
A nightly build of main (pre-release `nightly-YYYYMMDD`, the same
archives) comes out each day main has changed.
Every archive, `checksums.txt` and (for a tag) NuGet package of a release
or nightly has a SLSA build-provenance attestation from
`release.yml` on a GitHub-hosted runner:

```sh
gh attestation verify cslinux_v0.1.0_linux_amd64.tar.gz -R guitarrapc/cs-linux \
  --signer-workflow guitarrapc/cs-linux/.github/workflows/release.yml
```

```sh
curl -fsSLO https://github.com/guitarrapc/cs-linux/releases/download/v0.1.0/cslinux_v0.1.0_linux_amd64.tar.gz
tar xzf cslinux_v0.1.0_linux_amd64.tar.gz && cd cslinux_v0.1.0_linux_amd64 && ./cslinux version
```

It is also a .NET tool on nuget.org, `CsLinux.Cli`: the same native
binary, one package for each system, so the tool needs no .NET runtime
to run.

```sh
dotnet tool install -g CsLinux.Cli
cslinux version
```

```sh
cslinux                                               # interactive busybox shell; exit or Ctrl-D powers off, Ctrl-] stops the machine
cslinux -c 'uname -a'                                 # run a command, then power off
cslinux -v ./src:/work -v ./data:/data:ro -w /work -c 'ls; wc -l /data/*.csv'
cslinux -p 8080:80 -c 'printf "HTTP/1.0 200 OK\r\n\r\nhello\n" | nc -l -p 80'
cslinux --allow example.com:80 -c 'wget -qO- http://example.com/ | head -c 100'
cslinux --image alpine -c 'cat /etc/os-release'      # pulled from Docker Hub once, then cached
cslinux --distro debian --allow '*'                   # Debian with apt (Alpine: --distro alpine, apk), downloaded once
cslinux --distro debian --data debian.img --allow '*' # the same, with what you install kept in debian.img
cslinux --image postgres:17-alpine -m 512 -e POSTGRES_PASSWORD=pw -v pgdata:/var/lib/postgresql/data -p 5432:5432
cslinux run -p 8080:80 nginx                          # docker-like: run, pull, save -o, images, rmi
```

The machine has no network unless `--allow` names what it may reach,
and a published port is on 127.0.0.1 unless the flag names another
address. Without `--distro` or `--image` the root is the base system,
BusyBox with no package manager; `--distro alpine` and `--distro debian`
boot unkernel's Alpine (apk) and Debian (apt) images instead, downloaded
from the unkernel release the kernel comes from on first use, checked
against pinned digests and cached (`CSLINUX_CACHE` moves the cache).
cslinux says so on stderr when its console, or a command that calls apk
or apt, would find no package manager or no network.

| option | meaning |
| --- | --- |
| `-m <MiB>` | guest memory (default 256) |
| `--cpus <n>` | guest CPUs (default 1, at most 16). More than one runs unkernel's SMP kernel, one instance per CPU on threads of its own; `--jit=block` translates on every CPU (see [Several CPUs](#several-cpus)) |
| `--trim <seconds>` | every `<seconds>`, give the host memory behind the guest's free pages back to the operating system (see [Giving memory back](#giving-memory-back)) |
| `--cmdline <text>` | kernel command line (default from the kernel bundle) |
| `--initrd <file>` | initramfs (cpio) instead of the bundled busybox one |
| `--disk <file>` / `--disk-ro <file>` | attach a block device |
| `--data <file>` | a persistent data disk, made on first use from the kernel's template (an empty ext4 file system labelled `kwdata`, 4 GiB, sparse): with `--distro`, the distribution's changes go there instead of to memory, so what apt or apk installed is there at the next boot with the same file. cslinux runs `sync` in the guest before it stops the machine |
| `--distro <name\|file>` | boot a distribution as the root, under an overlay kept in memory: `alpine` or `debian`, downloaded once from unkernel's release, or an image file (an erofs or ext4 file system labelled `kwroot`, as unkernel publishes them) |
| `--image <image>` | run in a linux/arm64 OCI image: a reference (`alpine`, `ghcr.io/o/r:tag`), pulled once, or a path (an OCI layout directory or tar, a `docker save` tar, or a converted image). Without a command, the image's entrypoint runs. Images are cached in `CSLINUX_IMAGE_CACHE` or the user's cache directory; `CSLINUX_REGISTRY_USER`/`CSLINUX_REGISTRY_PASSWORD` log in |
| `--jit=block`, `--jit`, `--jit=none` | how the guest's code runs: `--jit=block` (the default) the basic-block JIT, where the host can run machine code that cslinux writes (else the guest CPU interprets), after each CPU's first 30 million instructions, which the guest CPU interprets so that short commands do not pay for translation (`CSLINUX_BBJIT_WARMUP` sets another count, 0 none); `--jit` (or `--jit=region`) the region JIT; `--jit=none` (or `--no-jit`) the guest CPU interprets everything |
| `--deterministic`, `--record <file>`, `--replay <file>` | run on virtual time with seeded randomness, host events only at the guest's idles, one CPU at a time; `--record` also writes which idle took each host event, and `--replay` repeats that run instruction for instruction (see [Speed](#speed)) |
| `--display[=<w>x<h>]` | give the guest a display (`/dev/fb0`, 1024x768 by default) and an evdev keyboard, mouse and tablet, shown by a web page cslinux serves (unkernel's kwfb and kwinput) |
| `--display=window` | the same page, but each Wayland app of the guest gets a window of its own there instead of one screen: the guest starts wland's relay (`kw.wayland=1`; unkernel's Debian image), whose apps' buffers the page reads in place (kwshm), and with `--gpu --gl` GL apps draw on the page's GPU (see below) |
| `--sound` | give the guest a sound card (ALSA `hw:0,0` and `/dev/dsp`, playback; unkernel's kwsnd), played by the display's page (needs `--display`) |
| `--gpu` | give the guest a virtio-gpu (`/dev/dri/card0` and `renderD128`, KMS; 3D too with `--gl`) on the display, so KMS clients (Wayland compositors, X's modesetting driver, `modetest`) show there (needs `--display`) |
| `--gl` | offload the guest's GL to the display page's WebGL2: with `--gpu` the virtio-gpu has virgl 3D, so Mesa's `virgl` driver (X's modesetting with glamor, Wayland compositors, GL programs) renders there; without it, programs that use Mesa's `virpipe` driver (`GALLIUM_DRIVER=virpipe`, unkernel's vtest path) do. Either way they render on the browser's GPU through virglrenderer, which the page loads from unkernel's release on first use (needs `--display`) |
| `--va` | decode the guest's video in the display page's WebCodecs `VideoDecoder` (VA-API: VP9, H.264, AV1; the base's `kw_drv_video.so`, which libva loads for the virtio-gpu device); implies `--gpu` (needs `--display`) |
| `--display-listen [<ip>:]<port>` | where that page is served (default `127.0.0.1:6080`; port 0: any free port) |
| `--display-wait` | boot only once a page shows the display: GL (`--gl`) and video decoding (`--va`) are the page's, so a program that starts with the machine (a compositor, a browser) without a page falls back to the CPU for good |
| `-c, --command <cmd>` | run `sh -c <cmd>` in the guest; its stdout, stderr, stdin and exit code become cslinux's |
| `-- <program> [args...]` | run a program in the guest the same way |
| `-e KEY=VALUE` / `-w <dir>` / `-u <user>` | environment, working directory and user of the command |
| `-t, --tty` | run the command on a terminal (pty) of the guest |
| `-v, --volume <host>:<guest>[:ro]` | mount a host directory at a guest path, read-only with `:ro` (repeatable); a name that is no directory (`pgdata:/var/lib/postgresql/data`), or a file (`<file>.img:<guest>`), is a volume (see [Volumes](#volumes)) |
| `--put <host>:<dir>` / `--get <path>:<host>` | copy a host file or directory into the guest before the command, or out of it afterwards |
| `-p, --publish [<ip>:]<host port>:<guest port>[/udp]` | carry TCP connections, or with `/udp` datagrams, to a host port (127.0.0.1 unless `<ip>` is given) to a guest port (repeatable) |
| `--allow <host>[:<port>]` | let the guest reach a host: a name, `*.suffix`, an address, a prefix or `*` (repeatable; default: no network) |
| `--deny <host>[:<port>]` | block a host whatever `--allow` says (repeatable) |
| `--allow-private-ip` | let the `--allow` rules cover private and loopback addresses too |
| `--proxy <url>` | make the guest's TCP connections through an HTTP proxy (CONNECT), which resolves the names too: for a host that reaches the internet only through one (`--proxy "$HTTPS_PROXY"`); UDP is refused |
| `--console` | with a command, also show the guest's console (boot log) on stderr |
| `--timeout <sec>` | stop the machine after this many seconds (exit code 124 with a command) |

With `--display`, cslinux prints the page's address
(`http://127.0.0.1:6080/`): open it in a browser to see the guest's
framebuffer and to type and point in it. Keys go to the guest's console
until a guest program opens the keyboard. With `--sound`, the page plays
what the guest plays once you click the picture or press a key in it
(browsers start sound only then). The page answers only to its
own address and origin, so other web sites cannot drive the guest. On
unkernel's Debian image, `glimmer` is a small game on the display, and X
with the fbdev and evdev drivers uses it as it is
(`/etc/X11/xorg.conf.d/10-kw-fb.conf`):

```sh
cslinux --distro debian -m 1024 --display --sound -c glimmer
```

With `--gl`, the page runs the guest's GL commands on the browser's
WebGL2 (virglrenderer compiled to wasm, `virgl.mjs` and `virgl.wasm`
from unkernel's release, downloaded once and checked against pinned
digests) and sends the results back, so a GL program under X draws with
the host's GPU while the guest CPU only issues commands. The program
asks for it with `GALLIUM_DRIVER=virpipe`; only one page renders at a
time, and GL programs wait while no page is open (`glxgears` is in Debian's
`mesa-utils`):

```sh
cslinux --distro debian -m 2048 --display --gl \
  -c 'sudo X :0 & sleep 5; DISPLAY=:0 GALLIUM_DRIVER=virpipe glxgears'
```

With `--gpu --gl` the guest's virtio-gpu has virgl 3D: the stock
virtio_gpu DRM driver and Mesa's `virgl` driver send their commands to
the page (unkernel's GpuRenderer on the same virglrenderer), which also
presents the scanout, so frames never cross the socket. X's modesetting
driver renders with glamor there and GL programs need no environment
variable. The renderer's state lives in the page: open it before GL
programs start (capsets fail at once while no page is open, and Mesa
falls back to software), and restart them after reloading it. Debian's
image uses fbdev for X by default; for modesetting, point X at a
configuration directory with a `Driver "modesetting"` device:

```sh
cslinux --distro debian -m 2048 --display --gpu --gl \
  -c 'mkdir /tmp/x; printf "Section \"Device\"\n Identifier \"g\"\n Driver \"modesetting\"\nEndSection\n" > /tmp/x/ms.conf;
      cp /etc/X11/xorg.conf.d/20-kw-input.conf /tmp/x; sudo X :0 -configdir /tmp/x & sleep 5; DISPLAY=:0 glxgears'
```

With `--va`, programs that decode with VA-API (ffmpeg's and mpv's
`vaapi` hwaccel) hand each picture to the page, whose WebCodecs decoder
(in hardware where the browser has one) sends it back. A 360p VP9 clip
of 600 frames took 36.7 s to decode in software in the guest and 7.3 s
through `--va` (cloud x64 host, `--jit=block`, headless Chromium's software
decoder; `ffmpeg` and `vainfo` installed from Debian):

```sh
cslinux --distro debian -m 2048 --display --va \
  -c 'vainfo --display drm; ffmpeg -hwaccel vaapi -i clip.webm -f null -'
```

Browsers use `--va` too when they composite with the virtio-gpu's GL.
Chromium does so on Wayland (as unkernel runs it), for example under the
`cage` kiosk compositor (`cage`, `chromium`, `udev`, `libva2` and
`libva-drm2` installed from Debian; the image starts no udev daemon, and
libinput finds the display's keyboard, mouse and tablet only through one;
without libva, Chromium decodes on the guest's CPU). A 720p VP9 clip
(30 fps) played at 0.1x real time with Chromium's software decoder,
showing about 0.3 frames per second; with `--gpu --gl --va` it plays at
0.85x, showing about 11 frames per second on one CPU, and at real time
showing about 23 with `--cpus 2` (same host as above; the viewer was headless Chromium, decoding
and compositing in software). Install them once on a data disk, and
every later boot with it has them. `--display-wait` holds the boot until the
page is open, so that cage and Chromium find the page's GL and decoder:

```sh
cslinux --distro debian --data gui.img --allow '*' \
  -c 'sudo apt-get update && sudo apt-get install -y --no-install-recommends cage chromium udev libva2 libva-drm2'
cslinux --distro debian --data gui.img -m 3500 --cpus 2 --display=1280x720 --gpu --gl --va --sound --display-wait -c '
  export XDG_RUNTIME_DIR=/tmp/xdg LIBSEAT_BACKEND=noop WLR_RENDERER=gles2 \
         WLR_NO_HARDWARE_CURSORS=1
  mkdir -p -m 700 $XDG_RUNTIME_DIR
  sudo /usr/lib/systemd/systemd-udevd --daemon; sudo udevadm trigger; sudo udevadm settle
  sudo -E cage -- chromium --no-sandbox --ozone-platform=wayland \
    --hardware-video-device-path=/dev/dri/renderD128 \
    --enable-features=VaapiVideoDecoder,VaapiIgnoreDriverChecks,VaapiVideoDecodeLinuxGL,AcceleratedVideoDecodeLinuxGL \
    file:///tmp/clip.html'
```

Chromium plays sound through ALSA (it finds no PulseAudio), so with
`--sound` the page plays it once you click the picture.

On an Apple M4 Mac mini (viewer in the host's Chrome, `--cpus 4`), 60 fps
VP9 from a web server played at about 59 frames per second at 720p and
1080p. YouTube played (480p AV1, about 27 frames per second) but stopped
signed-out sessions at 1:00 of the video: its servers stop sending media
to this Chromium, whatever the network path (the host's Chrome with the
guest's user agent is stopped too). Install `fonts-noto-cjk` for Chinese,
Japanese and Korean text.

Signed out, YouTube stops some videos 40 to 60 s in for this client even
when its attestation token arrives in time; signed in to a Google account
in the guest's Chrome (profile kept on a `-v` mount, `--user-data-dir`),
every video tried played to the end: 1080p30 and forced 720p60 at full
frame rate, real time, under 1% dropped (Apple M4 Mac mini, `--cpus 4`,
`--jit=block`, Chrome for Testing 159 for linux-arm64 with
`--js-flags=--jitless`, which starts pages sooner in the guest, and
`--blink-settings=preferredColorScheme=1`, which saves YouTube's reload
for its dark theme).

The page's counters are in its DevTools console as `cslinux.va.stats`
and `cslinux.gpu.stats`.

With `--display=window`, there is no screen and no compositor in the
guest: each Wayland app's window is a window of its own in the page,
which you move, resize, focus and type in there, as with WSLg. The
guest's init starts [wland](https://github.com/pithings/wland)'s relay
(`wlandr`, in unkernel's Debian image) for the image's user; it is the
Wayland server the apps connect to, and it forwards their protocol over
vsock to wland's compositor (WebAssembly, bundled) in the page. An
app's shared-memory buffer is not copied into the stream: the relay
exports it through kwshm (`MachineConfig.Shm`), and the page reads the
damaged rectangles straight from the guest's pages. With `--gpu --gl`, a
GL app's buffer is a virtio-gpu resource that the page's renderer
already holds, so its picture never leaves the browser's GPU. X apps get
windows too through xwayland-satellite once Xwayland is installed.
Plain commands from a login shell are in the Wayland session; elsewhere
`wland CMD` starts CMD in it (`sudo /usr/lib/kw/bin/wland CMD` for root):

```sh
cslinux --distro debian --data gui.img --allow '*' \
  -c 'sudo apt-get update && sudo apt-get install -y foot weston'
cslinux --distro debian --data gui.img -m 3000 --cpus 2 --display=window --gpu --gl --display-wait \
  -c 'wland weston-simple-egl & wland foot'
```

The keyboard layout the apps get follows the browser's language (`jp`
for Japanese, else `us`). The window list is `cslinux.wland.windows()`
in the page's DevTools console.

`cslinux run [options] IMAGE [ARG...]` takes the options above plus
`--entrypoint` and `-i`, with 512 MiB by default; Ctrl-C sends the
image's stop signal, and SIGKILL 10 s later. `cslinux pull IMAGE...`,
`cslinux save -o FILE IMAGE`, `cslinux images` and `cslinux rmi IMAGE...`
work on the image cache.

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

Served are images (pull, list, inspect, remove), containers (create,
start, attach, wait, logs, inspect, list, stop, restart, kill, remove,
resize), exec, `docker cp`, networks whose containers find each
other by name and by their aliases (docker compose's service names), and
volumes (`docker volume`, `-v NAME:PATH`, `--mount type=volume`, and
compose's `volumes:`), which are cs-linux's [volumes](#volumes), kept
where `cslinux -v NAME:PATH` keeps them (`EngineOptions.VolumeDirectory`).
A volume is the disk of one machine at a time: two running containers
cannot share one. Containers reach every public host by default
(`EngineOptions.Network`). Building images and events are not served.

```yaml
# docker compose up -d, down, and up again: the data is still there; down -v removes it.
services:
  db:
    image: postgres:17-alpine
    environment: { POSTGRES_PASSWORD: pw }
    volumes: [ "pgdata:/var/lib/postgresql/data" ]
    ports: [ "5432:5432" ]
volumes:
  pgdata:
```

## The MachineConfig

A default `MachineConfig` is a machine that can do nothing outside
itself. Each property gives it one thing:

| Property | What the machine gets |
| --- | --- |
| `Image` | its root file system: a distribution image (`DistroImage.Open`, an erofs or ext4 file system labelled `kwroot`) or an OCI image (`OciImage`) |
| `Mounts` | directories of the host at guest paths; read-only if asked |
| `Disks` | block devices, read-write or read-only |
| `Volumes` | persistent disks of their own, mounted at paths of its root, as docker's volumes (see [Volumes](#volumes)) |
| `Network` | what it may reach: `Allow` and `Deny` rules (`new NetworkRule("*.nuget.org", 443)`), and `Permit`, a delegate for what no rule decides; nothing by default. `Connect` carries an allowed connection, to the host's network or to a server in the process. `Join`, `Name` and `Aliases` put it on a `MachineNetwork`. `Proxy` sends the connections through an HTTP proxy, which resolves the names |
| `Programs` | .NET delegates of the host that run as processes of the guest; `MaxHostPrograms` bounds how many run at once |
| `MemoryBytes` | the guest's memory (256 MiB by default) |
| `ExecTimeout`, `MaxExecOutputBytes` | a time limit and an output limit for `ExecAsync` |
| `Jit` | how the guest's code runs: `GuestJit.None` (the default, interpreted), `GuestJit.Region` or `GuestJit.BasicBlock` |
| `Display` | a display (`/dev/fb0`) of that size and evdev input devices; `Machine.Display` reads its frames and sends keys and pointer events, and `Viewer.DisplayViewer` shows it in a web browser |
| `Gpu` | a virtio-gpu (KMS) on the display: a KMS client's scanout is shown instead of the framebuffer while it has one; with `Gl` it has virgl 3D, rendered and presented by one viewer page (unkernel's GpuRenderer) |
| `Gl` | the guest's GL rendered by the viewer page's WebGL2: the base's vtest forwarder (`kwbox vtest bridge`) is started at boot and its stream goes to one viewer page at a time |
| `Va` | the guest's VA-API decoding done by the viewer page's WebCodecs (unkernel's VA host, bundled); needs `Gpu` |
| `Sound` | a sound card (playback); `Machine.Sound` hands over what the guest plays, and the viewer page plays it |
| `Wayland` | the guest's Wayland apps as windows of their own in the viewer page (`kw.wayland=1`, wland's relay over vsock port 1023 to wland's compositor in the page, buffers through `Shm`); needs `Display` |
| `Shm` | `/dev/kwshm` (unkernel's kwshm): `Machine.Shm` reads and writes the guest's shmem files (`/dev/shm`, memfds a guest program exports) in place, by name or by export id |
| `Cmdline`, `Initrd`, `Console` | the kernel command line, the initramfs, and where the guest's console goes |

`Mounts`, `Disks`, `Network` and `Programs` are the only ways a machine
reaches outside itself, each as far as it is given. A host directory
mount keeps the guest inside the directory: the host serves it over
9P2000.L, walks paths one name at a time and refuses a symbolic link on
the way, so no path leads out, not through `..` and not through a
symbolic link. The guest sees every file as owned by uid 1000.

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

## Volumes

A `Volume` is what `docker run -v NAME:PATH` gives: a disk of the
machine's own, kept in a file of the host, whose ext4 file system the
machine has mounted at the path of its root (of the image's root, with an
image) before any of its programs start. As docker's, a volume that is
empty when it is mounted takes what the image has at that path (its
files, owner and mode; not with `NoCopy`). Unlike a
host directory, its owners and modes are the guest's, so a server that
must own its data directory, as PostgreSQL must, can keep it there.

```csharp
var config = new MachineConfig { Image = postgres, MemoryBytes = 512UL << 20 };
config.Volumes.Add(Volume.Named("pgdata", "/var/lib/postgresql/data"));
using var db = new Machine(config);
_ = db.RunAsync();
var entrypoint = db.EntrypointCommand();
await using var server = await db.StartProcessAsync(
    new GuestCommand(entrypoint.Args[0], entrypoint.Args.Skip(1)) { Env = ["POSTGRES_PASSWORD=pw"] });
// ...
server.Signal(postgres.Config.StopSignalName);   // as docker stop: PostgreSQL's is SIGINT
await server.Exited;
await db.SyncAsync();                            // what the guest wrote is in the file
```

`Volume.Named` keeps the file in `Volume.Directory` (`volumes` in
CSLINUX_CACHE, or in the user's cache directory); `new Volume(path,
guestPath)` keeps it where it says. The file is made on first use from
the kernel's data disk template: 4 GiB, sparse, so it takes only what the
guest writes. One machine at a time uses a volume. `cslinux` stops its
command with the image's stop signal on Ctrl-C or SIGTERM and syncs
before the machine stops.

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

The guest's end is go-linux's `internal/hostprog/guest` helper,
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

## Several CPUs

`MachineConfig.Cpus` (CLI `--cpus`) above 1 runs the SMP kernel of the
same unkernel release (`LinuxWasm2Cs.KernelSmp`): one instance of the
kernel per CPU, on threads of its own, all on one shared memory. The
kernel's CPUs signal each other through that memory (wait and notify),
and the guest's programs run at the same time. The other CPUs come up
once boot first goes idle, so `nproc` may show 1 for a moment.

```csharp
using var vm = new Machine(new MachineConfig { Cpus = 4, Jit = GuestJit.BasicBlock });
```

| NativeAOT, linux-x64 (4-core VM), four busy shell loops of 300,000 | 1 CPU | 2 CPUs | 4 CPUs |
| --- | ---: | ---: | ---: |
| interpreter | 129 s | 64 s | 32-38 s |
| `--jit=block` | 11.1-12.0 s | 6.1-8.7 s | 3.6-3.9 s |

With `GuestJit.BasicBlock` every CPU translates the guest's code itself:
its instance's kw_run and TLB hooks go to a block JIT of its own, with
its own translations and code arena (the SMP kernel's build inlines
kw_run; LinuxWasm2Cs moves it back out into a table slot). Exclusives
and LSE atomics are host atomics, as on one CPU. On several CPUs the
translated code also orders its memory accesses for the others: DMB and
DSB (and STLR after its store) are an `mfence` on x64 where they order
stores before loads, and DMB ISH, ISHLD or ISHST around them and LDAR
and STLR on arm64. Code another CPU changed reaches a CPU at its next
return to the dispatcher (an ISB is one, as is every interrupt): IC IVAU
goes to kwemu, which drops the page's translations there, and the other
CPUs drop theirs from a shared log. Blocks the native code generator
refuses stay with kwemu there, not with the IL back end, whose exclusive
store is not a host atomic. `GuestJit.Region` applies to one CPU only.

A machine of several CPUs is saved and restored like one of a single CPU.
The kernel parks every CPU's tasks and holds the other CPUs in their idle
loop while CPU 0 hands the memory over; a restore starts CPU 0 at
`kw_resume`, and the kernel asks for the others, which the host enters at
`kw_secondary_resume`. Each CPU's tasks resume on it, so the restored
machine has the snapshot's `Cpus` (a config left at 1 takes them; another
count is refused). Snapshots after boot (JIT, linux-x64, 4 cores): 16 MiB
on 1 CPU, 23 MiB on 2, 31 MiB on 4 (each CPU has kwemu state of its
own), saved in about 50 ms, the restored machine's first answer in 80 to
100 ms.

## Giving memory back

The host process takes a page of the guest's memory when the guest first
touches it, and keeps it after the guest frees it (a deleted file of a
tmpfs, a program that ended). `vm.TrimMemoryAsync()` gives the memory
behind the guest's free pages back to the operating system: the kernel
brings its tasks to rest as for a snapshot, lists the pages its
allocator holds free, and the host discards them (`madvise` on Linux);
they read as zeros and take memory again when the guest next uses them.
The guest is paused for a few milliseconds, and its file cache stays.
`MachineConfig.TrimInterval` (CLI `--trim <seconds>`) trims
periodically, and `vm.TrimStatistics` counts what was given back.

```csharp
var trim = await vm.TrimMemoryAsync(); // trim.FreeBytes, trim.DiscardedBytes
```

## Speed

Measured on x64 (4 cores):

| | |
| --- | ---: |
| boot of the base system to a ready shell | 0.1 to 1 s (with and without ahead-of-time compilation) |
| one `ExecAsync` | about 4 ms |
| snapshot of a machine just booted (14 MiB) | about 30 ms |

The guest's processor is emulated. Measured inside the guest, without
the guest JIT:

| | shell loop, 20,000 iterations | `dd 8M \| sha256sum` |
| --- | --- | --- |
| cslinux, published (ReadyToRun) | 2.2 s | 1.0 s |
| cslinux, NativeAOT | 2.3 s | 1.0 s |
| cslinux, `dotnet run` (JIT) | 3.5 s | 1.8 s |
| go-linux (wasm2go, same kernel) | 2.5 s | 1.3 s |

Use `dotnet publish` (NativeAOT, or ReadyToRun) rather than `dotnet run`: the
emulator's dispatch functions are very large, and the .NET JIT compiles
methods over its size limits without optimization.

The NativeAOT binary is compiled with a profile of the CLI running shell
commands (static PGO; `src/CsLinux.Cli/pgo`, made by `scripts/pgo.sh`):
process creation is 15-17% faster with it, `find` 4-7%. `-p:CslinuxPgo=false`
publishes without it.

`MachineConfig.Jit` compiles the guest's code. Both JITs are off by
default. Under NativeAOT the BasicBlock JIT runs on Linux and Windows x64 and on Linux, Windows and macOS arm64 (on macOS where
threads can switch MAP_JIT memory between writable and executable, which macOS virtual machines cannot), where it
writes machine code itself; blocks it cannot write stay with the guest
CPU. The Region JIT and the IL path need dynamic code and are off there.

| NativeAOT, linux-x64 | interpreter | `--jit=block` |
| --- | ---: | ---: |
| shell loop, 100,000 iterations | 12.5 s | 0.87 s (14.5×) |
| `/proc/uptime` read, 20,000 times | 3.35 s | 0.27 s (12.6×) |
| `seq 100000 \| sort -r` | 5.24 s | 0.78 s (6.7×) |
| `dd 16M \| sha256sum` | 2.34 s | 0.119 s (19.8×) |
| `dd 32M` to a file, `cat`, `rm` | 10.3 ms | 9.7 ms (1.06×) |
| `/bin/true` 300 times | 121 ms | 85 ms (1.43×) |

(`bench/CsLinux.Bench` published with `-p:PublishAot=true
-p:PublishReadyToRun=false`, medians of three interleaved rounds as
below. Spawning with the block JIT took 68, 85 and 99 ms in the three
rounds: this host's slow memory phases, described below.)

- `GuestJit.BasicBlock` (`--jit=block`) takes over the guest CPU's
  `kw_run` (wasm2cs's `--table-calls` routes the kernel's calls to it)
  and translates each basic block of the guest's code that has run 16
  times, with the hot blocks on its page that it branches or returns to
  (up to 32 blocks, 512 instructions). On Linux and Windows x64 it emits x64
  machine code straight into an executable arena, with sp, x30, x0-x3,
  x19, x20 and x29 kept in host registers and flags taken from the
  host's. On arm64 hosts it emits arm64 machine code: the guest's own
  instructions with their registers renamed (x0-x8, x19-x26, x28-x30 and
  sp kept in host registers, NZCV in the host's), SIMD and floating point
  run on the host's V registers where it has the features. With
  `CSLINUX_BBJIT_NATIVE=0` (and a runtime with dynamic code) it emits
  IL (`DynamicMethod`). Loads and stores go through a two-way software
  TLB of the guest's page tables, checked inline; on x64, those through sp
  or the frame pointer (x29) first try the page sp's last found, and a
  base register's in a loop that leaves or steps it the page its last
  found, with one compare. The x64 load or store then addresses the page
  plus the offset in it (`[page + offset]`), without adding them first,
  and the TLB's set comes from one BMI2 `rorx` where the host has it
  (`CSLINUX_BBJIT_BMI2=0`: not). Loads, or stores, one after another
  through one base register within 256 bytes share one look-up: the
  first tests that the group's bytes lie in the page it found (else it
  runs alone and the block is left after it), the others take their
  offset in that page from the base register (`CSLINUX_BBJIT_GROUP=<bytes>`
  sets the span, 0 turns groups off). AdvSIMD, floating
  point, AES, SHA-1/SHA-256 and CRC32 instructions the x64 code calls out
  for to a C# implementation on the same registers (FPCR other than the default
  goes to the guest CPU, and FPSR's exception flags are not kept). What
  it does not translate (SIMD loads and stores of structures, system
  instructions, faults and system calls) runs on the guest CPU. Native
  code is made and checked on threads of their own while the guest CPU
  runs the block (three per guest CPU with four or more host CPUs on x64,
  two with one guest CPU on arm64, else one; `CSLINUX_BBJIT_WORKERS=<n>`
  sets the count, `CSLINUX_BBJIT_ASYNC=0` makes it on the guest's thread;
  with more than one and one guest CPU, an idle worker polls the queue
  for 500 µs before it sleeps, so the guest's thread
  rarely has to wake one, `CSLINUX_BBJIT_POLL=<µs>` sets it), a block the CPU keeps coming back to
  before it is made going to the front of their queue; IL blocks (those it refuses) are compiled on the
  thread pool, the busiest first. Until its native code is ready, a block
  runs on a first tier in cslinux: the integer instructions, branches,
  loads and stores (general and SIMD&FP registers, LSE atomics), and the
  AdvSIMD and floating point instructions the x64 code calls out for, as
  the translator decodes them, on the native
  code's registers and TLB, with the guest CPU for any other instruction
  (an entry into the guest CPU costs about a microsecond on cold code;
  `CSLINUX_BBJIT_INTERP=0` leaves those blocks to the guest CPU, `only`
  translates nothing, which tests use). `CSLINUX_BBJIT_VERIFY` checks
  translations against the guest CPU while a workload runs (shadow runs,
  below).
  `CSLINUX_BBJIT_FALLBACKS=<file>` writes the instructions left to the
  guest CPU, by word and count, when the process exits. Machine
  code is checked before it runs (below; `CSLINUX_BBJIT_CHECK=0`
  turns the check off), and `CSLINUX_BBJIT_A64DRY=1` on x64 also
  translates every region to arm64 code and checks it, without running
  it, to test the arm64 back end on an x64 machine.
  With `--cpus` 2 or more the guest CPUs share one code arena
  (`CSLINUX_BBJIT_ARENA=cpu` gives each CPU its own): a CPU
  runs the code another made for the same instructions of the same page
  once it reaches them, instead of making its own. The code finds the
  CPU's jump cache and link slots at fixed offsets past its state, links
  across pages through those slots, and is guarded only when its page
  changes. A full arena is replaced by a new one (each CPU moves over at
  its next reset; `CSLINUX_BBJIT_ARENA_MB` sets the size, 64-1024). On
  `--cpus 4`: node runs that land on a CPU that has not run node yet take
  0.55-0.75 s instead of 0.9-1.1 s, and SDK `dotnet new` / `build` took
  22.1 / 25.9 s instead of 25.6 / 29.0 s. One guest CPU pinned with
  `taskset` is about 3% slower (cross-page links go through the slots).
  On an arm64 Mac mini (`--cpus 4`) a CPU that has not run node yet took
  0.38-0.41 s instead of 0.77-0.80 s, and SDK new + build took 16.6 s
  instead of 26.2 s.
- `GuestJit.Region` (`--jit`) compiles regions of hot code: once a
  block has run 2^17 instructions, the guest CPU translates it with the
  hot blocks it branches to into a small integer-only WebAssembly
  module, which the host compiles to IL and puts straight into the
  kernel's function table. A 32-bit guest address plus the memory's
  4 GiB guard cannot leave the reservation, so most accesses need no
  check. Floating-point, SIMD and system instructions call kwemu's own
  functions through the kernel's table, and an exit to another compiled
  region jumps straight to it (a .NET tail call; `CSLINUX_JIT_CHAIN=0`
  turns both off, as go-linux offers them: caps 1). kwemu also counts
  these chained exits towards growing a region, so a region along them
  is compiled again and again for longer: `sha256sum` right after the
  shell loop takes about 5% longer (254 → 268 ms; run alone, no change),
  while the loop, `/proc/uptime` and sort take 10–15% less. Regions too big for .NET to optimize are refused and
  interpreted. `Machine.JitStats` counts what it did. Each region .NET
  compiles would hold back its recompiling of the kernel's hot methods
  (it waits for 100 ms without a new method), so the CLI and the bench
  set `System.Runtime.TieredCompilation.CallCountingDelayMs` to 0.

Both JITs are off by default because they bear on security: they run
code that the guest chose, compiled by the host. What keeps a guest
inside its machine is not the JITs' correctness alone: translated code
reaches guest memory only through the software TLB, filled from the
guest's page tables with kwemu's permission checks, and the guest's
memory lies in a reservation with guard pages on both sides, so that an
access a bug lets through faults there instead of reaching the host's
memory. The native code's arena is W^X: the same memory is mapped twice,
read-write where code is copied in and read-execute where it runs (a
memfd on Linux, a section on Windows), so no page is both writable and
executable. Every host address translated code forms is a guest page's
host address plus the offset within the page, never the guest address
plus something, so a mispredicted TLB look-up (Spectre variant 1) reaches
no further than a page past guest memory. Every translation is also
checked on its machine code before it is copied in, as go-linux's
BasicBlockJIT does (`Arm64Verifier`, `X64Verifier`): each decodes the
words or bytes itself and runs a dataflow that gives each register a
kind (guest data, the state, a TLB entry, a guest page's host address,
the V register file, a link slot, a code pointer, or secret), and proves
that only known instructions appear, that branches stay in the code or
go through link slots, the jump cache and the runtime's stubs, that loads
and stores reach only the state, the TLB, guest pages from the TLB
(stores only through a write entry) and the V registers, that the
platform, frame, link and stack registers (x18, x29, x30 and sp; rsp)
are never named (but in the call forms below), and that no host address or other secret reaches a
guest register, the flags or guest memory. Code that fails is never run
(kwemu runs the region; `CSLINUX_BBJIT_TRACE=1` prints why). An exit to
another region is a direct jump that starts out pointing at its own
unlinked path (on arm64, at its chain through the jump cache); the
dispatcher points it, and the cell its check reads, at a region it has
just found holding, and writes nothing else into code (`CSLINUX_BBJIT_DIRECT=0`: through link slots instead).
On x64 a guest call (BL, BLR) is also a host call, and a guest return
(RET) to where the innermost one returns is the host's `ret`, which the
CPU's return stack predicts (`CSLINUX_BBJIT_HOSTCALL=0`: jumps only): a
call checks rsp against a limit the entry sets (64 calls deep), pushes the
return pc (a constant) and calls out; a return compares its pc with the
top frame's and returns only if they match, to the code after the call,
which drops the pc and goes on at it. A region that keeps guest registers
in host ones across a loop stores them before the call and the return
check and takes them up again after, as an entry does
(`CSLINUX_BBJIT_POOLCALL=0`: such regions only jump). `X64Verifier` allows push, call to
a label, ret and naming rsp only in exactly these forms, with no jump
into them, and checks the code after a call as an entry: the host stack
then only ever holds checked returns, above the entry's bottom frame,
which returns to the exit; the exit drops them all. arm64 does the same
with BL and RET: the BL goes to a `stp x9, x30, [sp, #-16]!` that pushes
the frame {return pc, host return}, the word after the BL pops it, and a
return loads the top frame's pc, compares it and, if it matches, loads
x30 from the frame and returns. `Arm64Verifier` allows sp and x30 only in
these words: a BL only to a frame push and with the pop right after it,
the push and the pop nowhere else and never as a branch target, a RET only
right after the load of the frame's x30, and the return pc pushed a
constant. The guest test programs (atomics, SIMD) run under
both the translator and the interpreter in the tests and must agree. Without a JIT, no
code is made from what the guest runs.

The verifier keeps the host safe from translated code; it does not prove
that a translation computes what the guest instruction does. A wrong
translation makes the guest compute something else, quietly, and timing
decides which runs go through it (code is translated on worker threads
while kwemu runs the block). So the block JIT can check itself against
kwemu, the reference, while a workload runs, and when the two disagree
it keeps a record that reproduces the disagreement without the workload:

- **Shadow runs** (`CSLINUX_BBJIT_VERIFY`). A shadow run runs a
  translation from the current state, puts the registers and every word
  of memory it changed back, has kwemu run as many instructions, and
  compares registers, NZCV, FPCR, FPSR.QC, the V registers, the pc it
  left at and every page it touched. The guest keeps kwemu's result, so a
  wrong translation never reaches it in a checked run. The pages are
  found through the TLB, which is emptied first, so that each page's
  first access misses and is copied before it is made (64 pages at most;
  the run then leaves for kwemu). `1` checks every block alone, `regions`
  every region, alone (no links: each comes back to the dispatcher);
  both are for debugging (about 100 times slower). `sample` (or
  `sample:N`) checks each translation's first run and one dispatcher
  entry in N (997) with links on, for normal runs (a few percent). After a
  divergence in sample mode every region is checked alone for 200,000
  entries, so that one that goes wrong again is found by itself rather
  than in a chain. On an SMP machine other CPUs write memory meanwhile,
  so only regions that write no memory are checked there.
- **On a divergence** cslinux prints the region, its words and what
  differs, and writes a bundle (JSON: the region's words at their
  addresses, its input registers, every page it touched as it was before,
  both results, the version, host and `CSLINUX_*` settings) to
  `CSLINUX_BBJIT_BUNDLE_DIR` (default `$TMPDIR/cslinux-bbjit`).
  `CSLINUX_BBJIT_ON_DIVERGENCE` says what then: `quarantine` (default:
  that start never runs translated again and every translation is
  dropped), `report`, or `abort` (the process stops at once, for CI and
  for a run that must not go on).
- **A repro from the bundle.** `scripts/bbjit-repro.py bundle.json -o
  repro.c` writes a guest program (no libc) that maps the bundle's pages
  at their addresses, puts the region's words in place (the rest of their
  pages UDF, SVC as BRK) and runs the region from the same registers 64
  times through signal frames. The first runs go through kwemu and the
  later ones through the translation, so `cslinux --jit=block -v
  .:/r -c /r/repro` prints `DIVERGENCE` and what differs if the bug is
  still there, and `all runs agree` once it is fixed; it runs under
  qemu-aarch64 and on arm64 Linux as well. The program is the regression
  test.
- **Deterministic mode** (`CSLINUX_BBJIT_DETERMINISTIC=1`) makes code on
  the guest's thread when a block reaches the threshold (no worker
  threads, no IL on the thread pool), so that a run translates at the
  same instruction every time and a sampled check picks the same runs.
  `--deterministic` turns it on with the rest of a deterministic run.
- **Record and replay** (`--deterministic`, `--record <file>`,
  `--replay <file>`; `MachineConfig.Deterministic`,
  `DeterministicRecord` and `DeterministicReplay` in the library). A
  deterministic run takes nothing from the host's timing:
  - The guest's clocks are virtual. They advance 1 µs at each read, and
    an idle with a timer skips to the timer at once. The wall clock
    starts at 2026-01-01.
  - `random_get` is a seeded PRNG.
  - Host interrupts reach the guest only at its idles, and so do vsock
    packets, network frames, console input and display input.
  - The block JIT translates synchronously.

  The kernel preempts user code by an instruction budget, so the guest
  then runs the same instructions in the same order as long as it gets
  the same host events at the same idles. `--record` writes which idle
  took which events, with the bytes of each packet, frame and input.
  `--replay` hands the guest those items at those idles and drops the
  host's own, waiting until the host has caught up (its vsock
  connections, and the bytes of its vsock streams and frames) before each. At
  each event the replay compares the virtual time, the count of clock
  reads and a hash of every packet and frame the guest has sent with the
  recording. It ends with `cslinux: replay: same run as the recording`
  or the first event where the two differ.
  
  A recording made with `--jit=block` replays the same with
  `--jit=none`. So a failure seen once under the block JIT can be rerun
  at will, interpreted to tell a translation bug from a guest bug, and
  with shadow runs or a fix to see whether the run changes. Recordings
  cover commands, mounts, `--put`, programs, network traffic (`--allow`)
  and console and display input. The host side runs again and must make
  the same connections.

  With `--cpus` above 1, one CPU runs at a time. The baton passes to the
  next ready CPU after each slice of 65,536 kernel steps, at a
  `sched_yield`, and when a CPU waits. The kernel's `memory.atomic.wait`
  and notify go to this scheduler (wasm2cs's `IThreadScheduler` and
  `StepBudget.SliceEnd`), so the CPUs interleave the same way on every
  run. When every CPU waits, the machine takes the host's events or
  skips to the earliest timeout. An SMP recording replays the same under
  the JIT mode it was recorded with. Native code takes no kernel steps,
  so `--jit=none` passes the baton at other points.
- **Fuzzing** (`scripts/jit-fuzz.sh`, `tests/CsLinux.Tests/Guest/fuzz.c`).
  A guest program writes 1-12 random instructions (integer data
  processing and flags, AdvSIMD and FP of any encoding, loads, stores and
  LSE atomics on a buffer) and a RET into an executable page, and runs
  them 12 times from the same random registers, V registers, NZCV, FPCR
  and buffer: the first runs on kwemu, the later ones translated, and
  every run must match the first. A seed reproduces a failure exactly
  (`/g/fuzz <seed> <cases>`), and a failing case prints its words and
  inputs. CI runs four seeds on every change and the compat workflow 40
  new seeds a day on x64 and arm64. Its first run found that on x64 a
  condition that always holds (CSEL ..., NV) clobbered lazy flags kept in
  the host's, which a later FCCMP read.
- `scripts/jit-safety-test.sh` (CI, x64 and arm64) tests all of this
  end to end: `CSLINUX_BBJIT_INJECT=movz-dead` makes the translator get
  one instruction wrong (`tests/CsLinux.Tests/Guest/inject.c` runs it);
  shadow runs must catch it, keep the guest right, write a bundle and
  quarantine it, `abort` must stop, and the bundle's repro must show the
  divergence with the bug and agree without it. Every region of the flags
  and atomics programs and a shell workload, sampled, must show no
  divergence.

If something goes wrong with `--jit=block`, run it again with
`CSLINUX_BBJIT_VERIFY=sample` (or `regions` if it is small) and attach
the bundle; `--jit=none` runs everything on kwemu.

When translated code itself faults (Linux x64 and arm64), a signal handler
in front of the runtime's own one reports it and stops the process. A few
instructions of machine code in a page of their own send a fault whose pc
is outside every arena on to the runtime's handler (a
NullReferenceException still works). A fault in an arena is a bug in the
block JIT, never the guest's doing. It prints the arena offset, the last
16 regions the dispatcher entered, the guest registers and the host's,
writes the same to `crash-<pid>.txt` in the bundle directory, and lets the
signal end the process: a hard stop rather than a guess at a state to go
on from (`CSLINUX_BBJIT_CRASH=0`: no handler). Both views of the arena
lie between 64 KiB of no-access guard pages on Linux, so code that runs
off either end, or a write past it, faults there.
`CSLINUX_BBJIT_ON_DIVERGENCE=disable` turns translation off for the rest
of a run after one divergence.

#### Threat model of the block JIT

- **What the guest controls**: all of its own code and data, including
  code written to defeat the translator (self-modifying code, code that
  races the translator, every encoding of every instruction).
- **What must hold**: the guest reaches nothing of the host process but
  its own memory and the devices cslinux gives it. Other machines in the
  same process (the Docker API, the library) stay apart. A wrong
  translation must at worst give the guest a wrong result, never host
  access.
- **What enforces it**, in order: guest memory is reached only through
  the software TLB, which is filled from the guest's page tables with
  kwemu's permission checks. Guest memory is a reservation with guard
  pages. Host addresses are page plus offset (Spectre v1). The arena is
  W^X, with two views (memfd on Linux, a section on Windows, MAP_JIT per
  thread on macOS) and guard pages on Linux. The verifier proves, on the
  machine code itself, which instructions, memory accesses and branch
  targets occur and that no secret flows to the guest; code it refuses
  never runs. Faults in the arena stop the process.
- **What is checked rather than proven**: that translations compute what
  kwemu computes. Shadow runs, the fuzzer, the guest test programs and the
  compat suites check this, and bundles and the repro make any
  disagreement reproducible.
- **What is left**: a bug in the verifier itself could let host-reaching
  code run. There is no second wall inside the process (no separate JIT
  process, no seccomp filter). For guests you do not trust, run cslinux
  under the operating system's own sandbox (a container, seccomp,
  AppArmor), or use `--jit=none`, which makes no code from what the guest
  runs. Windows and macOS have no crash handler and no arena guard pages
  yet. Where the host forbids executable memory (SELinux `execmem`,
  `vm.memfd_noexec`, Windows ACG, a hardened-runtime macOS app without
  the allow-jit entitlement), cslinux falls back to the interpreter.

`bench/CsLinux.Bench` runs go-linux's `BenchmarkGuest` workloads over
and over in one machine, as Go's `b.Loop()` does: each until its runs
stop getting faster (.NET recompiles the kernel's hot methods for many
seconds), then the median of its next runs, with their 10th and 90th
percentiles (`CSLINUX_BENCH_TRACE=1` prints every run, with what .NET
and the guest JIT compiled and ran during it). On x64 (4 cores, kernel
package 0.4.0, the IL path), medians of three interleaved rounds:

| | interpreter | `--jit` (region) | `--jit=block` | go-linux (arm64): RegionJIT / BasicBlockJIT |
| --- | ---: | ---: | ---: | ---: |
| shell loop, 100,000 iterations | 12.3 s | 4.11 s (3.0×) | 0.86 s (14.3×) | 2.1× / 12.8× |
| `/proc/uptime` read, 20,000 times | 3.33 s | 1.27 s (2.6×) | 0.26 s (12.9×) | |
| `seq 100000 \| sort -r` | 5.09 s | 1.93 s (2.6×) | 0.73 s (7.0×) | 1.7× / 4.1× |
| `dd 16M \| sha256sum` | 2.31 s | 0.28 s (8.1×) | 0.117 s (19.8×) | 6× / 12× |
| `dd 32M` to a file, `cat`, `rm` | 11.7 ms | 11.4 ms (1.03×) | 10.7 ms (1.09×) | — / 1.1× |
| `/bin/true` 300 times | 117 ms | 162 ms (0.72×) | 59.9 ms (1.95×) | — / 1.4× |

The long workloads repeat within 2 to 5% from round to round; the short
ones do not (block JIT spawning: 59.0, 59.9 and 92.5 ms). This machine
is a shared VM whose memory latency changes about twofold for tens of
seconds at a time (a pointer chase over 4 MiB: 25 or 55 ns an access),
and compiled guest code, which waits on memory more than the
interpreter, slows down with it: in the slow phases the block JIT runs
the same native instructions per run (11.5 million for 300 spawns) and
takes 1.5× as long, while the interpreter stays within a few percent.
The region JIT spawns processes more slowly than the interpreter: in a
short-lived process most entries into compiled code run one block and
leave, often at a system call, and the region JIT's mode of kwemu costs
about 17 ms of the 300 spawns even when no compiled code runs.
Spawning is mostly kernel work: the thread of an ended kernel task runs
the next new one (starting a thread took about 230 µs before it ran),
a task switch wakes its target on the CPU it leaves (another, idle CPU
took about 35 µs), and the TLB flush the kernel makes for each page it
maps skips pages without translations. go-linux's figures are from its
README; its JITs run only on arm64.

## Requirements

The .NET 11 SDK. The translated kernel,
[linuxwasm2cs](https://github.com/guitarrapc/linuxwasm2cs), comes from
nuget.org as the package `LinuxWasm2Cs`.

```sh
git clone https://github.com/guitarrapc/cs-linux
cd cs-linux
dotnet publish src/CsLinux.Cli -c Release -r linux-x64 -o out   # one native binary (NativeAOT, ~29 MB)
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

On Windows, as with go-linux:

- A host directory (`-v`, `Mounts`) has no Linux permissions: the guest
  sees 0777, or 0555 for a read-only file, and `chmod` changes only
  whether the file is read-only. Its names are case-insensitive, and a
  name Windows cannot keep (with `\` or `:`, or ending in `.` or a
  space) is refused.
- A symbolic link in a host directory needs Developer Mode (or an
  administrator).
- The block JIT compiles to IL: its x64 machine code is Linux-only.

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
