# The cslinux command

The README's [From the command line](../README.md#from-the-command-line) in full: how to get `cslinux`, what it runs, and every option.

## Installing

`cslinux` runs a machine, a command or an image. Each
[release](https://github.com/guitarrapc/cs-linux/releases) has it built
for Linux and macOS on amd64 and arm64 (and Windows, experimental, as a
zip), one native binary (NativeAOT) in an archive with the licenses and notices of what it carries
([THIRD-PARTY.md](../THIRD-PARTY.md)); or build it as in
[Requirements](../README.md#requirements). `cslinux version` tells which it is.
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

## What this host has

`cslinux info` lists `cslinux`'s features, one line each: whether it can be
used on this host, and the option that uses it or the reason why it cannot
be used. On Linux on x64:

```console
$ cslinux info
FEATURE         STATUS            OPTION OR REASON
block-jit       available         --jit=block (the default); x64 machine code
region-jit      unavailable       needs .NET's JIT, and this build has none (NativeAOT)
hypervisor      unavailable       needs an arm64 host, as the guest is arm64; this one is x64
direct          unavailable       needs an arm64 host, as the guest is arm64; this one is x64
cpus            available         --cpus <n>; up to 16
deterministic   available         --deterministic, --record, --replay
sandbox         available         --sandbox
images          available         cslinux run, --image, --distro; linux/arm64 images only
pull            available         cslinux pull <image>
dockerd         available         cslinux dockerd
network         needs permission  --allow <host>
ports           available         -p <host port>:<guest port>
shares          available         -v <host>:<guest>
share-symlinks  available         -v <host>:<guest>
volumes         available         -v <name>:<guest>, --data, --disk
snapshots       available         --save-snapshot, --restore
memory-return   available         on by default, --trim
display         available         --display
sound           available         --sound
gpu             available         --gpu
gl              available         --gl; needs WebGL2 in the browser that shows the display
video-decode    available         --va; needs WebCodecs in the browser that shows the display
```

| status | meaning |
| --- | --- |
| available | it can be used here, with the option named |
| needs permission | it can be used here, but the guest is refused it until the option allows it |
| needs setup | this system and processor can have it, but something is in the way, such as a user who may not open `/dev/kvm`, a container without Landlock, an executable without the hypervisor entitlement or a Linux without OpenSSL, which .NET needs to run almost any machine. The line says how to fix it where that is known |
| unavailable | this system, processor or build of `cslinux` cannot have it |
| not implemented | cs-linux does not have it for this system. Only `block-jit` is listed so, on a Mac with an Intel processor: the guest's CPU is interpreted there, which is slower |

Other features that cs-linux does not have for the system are not listed
(the process sandbox on macOS, say).

Most features work on every host. For those that do not (the JITs, the
hypervisor, direct execution, the process sandbox and symbolic links in
shares) the answers come from the checks that they make when a machine asks
for them: `info` makes the memory for machine code and an empty virtual
machine, and gives them back. For the process sandbox and direct execution
it asks the system for what they need without starting a process, so a start
can still fail for a reason that only a start finds. An option may also not go with another
(`--sandbox` with `--display`, say); the table below tells. In a program of
your own, `HostFeatures.CheckAll()` and `HostFeatures.Check(kind)` give the
same answers, for that program; `Check` also answers
`HostFeatureStatus.NotImplemented` for a feature that the list leaves out.

## Running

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

## Options

| option | meaning |
| --- | --- |
| `-m <MiB>` | guest memory (default 256, at most 65536: 64 GiB). The host reserves it and takes only the pages the guest touches |
| `--cpus <n>` | guest CPUs (default 1, at most 16). More than one runs unkernel's SMP kernel, one instance per CPU on threads of its own; `--jit=block` translates on every CPU (see [Several CPUs](cpus-and-memory.md#several-cpus)). A fraction (`0.5`, `1.5`; at least 0.01) limits the processor time the machine may use, on as many CPUs as that takes (see [Limiting the processor time](cpus-and-memory.md#limiting-the-processor-time)) |
| `--trim <seconds>` | every `<seconds>`, give the host memory behind the guest's free pages back to the operating system (see [Giving memory back](cpus-and-memory.md#giving-memory-back)) |
| `--cmdline <text>` | kernel command line (default from the kernel bundle) |
| `--initrd <file>` | initramfs (cpio) instead of the bundled busybox one |
| `--disk <file>` / `--disk-ro <file>` | attach a block device |
| `--data <file>` | a persistent data disk, made on first use from the kernel's template (an empty ext4 file system labelled `kwdata`, 4 GiB, sparse): with `--distro`, the distribution's changes go there instead of to memory, so what apt or apk installed is there at the next boot with the same file. cslinux runs `sync` in the guest before it stops the machine |
| `--distro <name\|file>` | boot a distribution as the root, under an overlay kept in memory: `alpine` or `debian`, downloaded once from unkernel's release, or an image file (an erofs or ext4 file system labelled `kwroot`, as unkernel publishes them) |
| `--image <image>` | run in a linux/arm64 OCI image: a reference (`alpine`, `ghcr.io/o/r:tag`), pulled once, or a path (an OCI layout directory or tar, a `docker save` tar, or a converted image). Without a command, the image's entrypoint runs. Images are cached in `CSLINUX_IMAGE_CACHE` or the user's cache directory; `CSLINUX_REGISTRY_USER`/`CSLINUX_REGISTRY_PASSWORD` log in |
| `--jit=block`, `--jit`, `--jit=none` | how the guest's code runs: `--jit=block` (the default) the basic-block JIT, where the host can run machine code that cslinux writes (else the guest CPU interprets), after each CPU's first 5 million instructions, which the guest CPU interprets so that short commands do not pay for translation (`CSLINUX_BBJIT_WARMUP` sets another count, 0 none); `--jit` (or `--jit=region`) the region JIT; `--jit=none` (or `--no-jit`) the guest CPU interprets everything: on one CPU (not `--deterministic`), cslinux's own decoded-form interpreter ([speed.md](speed.md#the-decoded-form-interpreter)), `CSLINUX_INTERP=kwemu` for kwemu's |
| `--jit-memory <MiB>` | the most memory the machine code of `--jit=block` may take, 64 to 1024 (the default). Memory is taken as code is made, so a small guest uses little either way; a limit is for a host with many machines, or one that runs for long. Full, all of it is dropped and what still runs is translated again (see [speed.md](speed.md#the-memory-of-the-block-jits-code)) |
| `--hypervisor` | run the guest's user code unchanged in a virtual machine of the host's hypervisor, Hypervisor.framework on macOS on Apple silicon or KVM on Linux on arm64 (with `--cpus` up to 15, not with `--deterministic`): nothing is translated, the kernel stays where it is. On Linux the user needs access to `/dev/kvm` (the `kvm` group). On macOS the executable must be signed with the `com.apple.security.hypervisor` entitlement (the release's `osx-arm64` binary is; else `codesign --force --sign - --entitlements src/CsLinux.Cli/hypervisor.entitlements cslinux`; a `dotnet publish -r osx-arm64` on a Mac signs it). Where there is no virtual machine cslinux says why and runs the guest's code by `--jit`. See [Speed](speed.md#the-guests-code-in-a-virtual-machine) |
| `--direct`, `--direct=none` | opt-in: run the guest's user code on this computer's own processor, unchanged, in processes that have the guest's memory and little else ([speed.md](speed.md)): several times faster for long work in the guest's own code. Linux 6.12 or later on arm64 with 4 KiB pages (`cslinux info` says whether here); elsewhere, and with `--hypervisor` or `--deterministic`, the run says why not and goes on by `--jit`. The guest then has the host processor's instructions, machines restored from one snapshot do not share its memory, and what keeps the guest's code in is seccomp and Landlock ([sandbox.md](sandbox.md)): bound its processes with cgroups. `--direct=none` turns it off where `CSLINUX_DIRECT=1` asks for it |
| `--sandbox` | run the machine's engine (its kernel, CPUs and memory) in a process of its own that can open no file, make no connection and start no program (Linux; Landlock and seccomp). Where that cannot be set up the machine does not start. On Linux `cslinux run` has it by default, and says so when it has to run without; `--sandbox=none` turns it off. Not with `--display`, `--sound`, `--gpu`, `--hypervisor` or `--deterministic`. See [sandbox.md](sandbox.md) |
| `--deterministic`, `--record <file>`, `--replay <file>` | run on virtual time with seeded randomness, host events only at the guest's idles, one CPU at a time; `--record` also writes which idle took each host event, and `--replay` repeats that run instruction for instruction (see [Record and replay](speed.md#checking-translations-against-kwemu)) |
| `--display[=<w>x<h>]` | give the guest a display (`/dev/fb0`, 1024x768 by default) and an evdev keyboard, mouse and tablet, shown by a web page cslinux serves (unkernel's kwfb and kwinput) |
| `--display=window` | the same page, but each Wayland app of the guest gets a window of its own there instead of one screen: the guest starts wland's relay (`kw.wayland=1`; unkernel's Debian image), whose apps' buffers the page reads in place (kwshm), and with `--gpu --gl` GL apps draw on the page's GPU (see below) |
| `--sound` | give the guest a sound card (ALSA `hw:0,0` and `/dev/dsp`, playback; unkernel's kwsnd), played by the display's page (needs `--display`) |
| `--gpu` | give the guest a virtio-gpu (`/dev/dri/card0` and `renderD128`, KMS; 3D too with `--gl`) on the display, so KMS clients (Wayland compositors, X's modesetting driver, `modetest`) show there (needs `--display`) |
| `--gl` | offload the guest's GL to the display page's WebGL2: with `--gpu` the virtio-gpu has virgl 3D, so Mesa's `virgl` driver (X's modesetting with glamor, Wayland compositors, GL programs) renders there; without it, programs that use Mesa's `virpipe` driver (`GALLIUM_DRIVER=virpipe`, unkernel's vtest path) do. Either way they render on the browser's GPU through virglrenderer, which the page loads from unkernel's release on first use (needs `--display`) |
| `--va` | decode the guest's video in the display page's WebCodecs `VideoDecoder` (VA-API: VP9, H.264, AV1; the base's `kw_drv_video.so`, which libva loads for the virtio-gpu device); implies `--gpu` (needs `--display`) |
| `--display-vnc <port>` | for guests that draw for a VNC server of their own (Android, Xvnc, wayvnc) and not on `/dev/fb0`: once a server without a password listens on that TCP port of the guest, the display's page shows its picture, at its size, and sends it the keys (as a US keyboard's) and the pointer; no `-p` and no network needed. Implies `--display` ([Android](android.md)) |
| `--display-listen [<ip>:]<port>` | where that page is served (default `127.0.0.1:6080`; port 0: any free port) |
| `--display-wait` | boot only once a page shows the display: GL (`--gl`) and video decoding (`--va`) are the page's, so a program that starts with the machine (a compositor, a browser) without a page falls back to the CPU for good |
| `-c, --command <cmd>` | run `sh -c <cmd>` in the guest; its stdout, stderr, stdin and exit code become cslinux's. When nobody reads the output any more (`\| head`) the command gets SIGPIPE, as in a shell's pipe (exit code 141); one that ignores it gets its stop signal at its first output 2 s or more later, and SIGKILL 10 s after that; if it writes nothing more, it runs to its end |
| `-- <program> [args...]` | run a program in the guest the same way |
| `-e KEY=VALUE` / `-w <dir>` / `-u <user>` | environment, working directory and user of the command |
| `-t, --tty` | run the command on a terminal (pty) of the guest |
| `-v, --volume <host>:<guest>[:ro]` | mount a host directory at a guest path, read-only with `:ro` (repeatable); a name that is no directory (`pgdata:/var/lib/postgresql/data`), or a file (`<file>.img:<guest>`), is a volume (see [Volumes](volumes.md)) |
| `--put <host>:<dir>` / `--get <path>:<host>` | copy a host file or directory into the guest before the command, or out of it afterwards |
| `-p, --publish [<ip>:]<host port>:<guest port>[/udp]` | carry TCP connections, or with `/udp` datagrams, to a host port (127.0.0.1 unless `<ip>` is given) to a guest port (repeatable) |
| `--allow <host>[:<port>]` | let the guest reach a host: a name, `*.suffix`, an address, a prefix or `*` (repeatable; default: no network) |
| `--deny <host>[:<port>]` | block a host whatever `--allow` says (repeatable) |
| `--allow-private-ip` | let the `--allow` rules cover private and loopback addresses too |
| `--proxy <url>` | make the guest's TCP connections through an HTTP proxy (CONNECT), which resolves the names too: for a host that reaches the internet only through one (`--proxy "$HTTPS_PROXY"`); UDP is refused |
| `--console` | with a command, also show the guest's console (boot log) on stderr |
| `--timeout <sec>` | stop the machine after this many seconds (exit code 124 with a command) |
| `--save-snapshot <file>` | once the command has exited, save the machine to `<file>`, the processes it left running included; needs a command |
| `--restore <file>` | continue a machine `--save-snapshot` saved, in this or another process, instead of booting one; the command (or the console) runs in it |

`--display`, `--sound`, `--gpu`, `--gl`, `--va` and `--display=window` are described in [display.md](display.md).

Machines start from boot templates: the first run of a kind of machine
boots it and saves it once its base system is up (in `templates` in the
cache, about 17 MB), and later runs resume it, which cuts the time of
a short command to a third (`cslinux -- true` about 35 ms). `CSLINUX_TEMPLATE=0`
boots each time; see [Time to the first result](speed.md#time-to-the-first-result).

## Snapshots in a file

`--save-snapshot` saves the machine once its command has exited, and
`--restore` continues it in any later `cslinux` process, any number of
times. Processes started in the background (`&`) go on running, and the
files the guest wrote in memory are there:

```sh
cslinux --save-snapshot m.snap -c 'echo saved > /tmp/note; (while :; do date >> /tmp/log; sleep 1; done) &'
cslinux --restore m.snap -c 'cat /tmp/note; tail -1 /tmp/log'
cslinux run --save-snapshot web.snap nginx:alpine sh -c 'nginx'
cslinux run --restore web.snap -p 8080:80 nginx:alpine sh -c 'wget -qO- localhost | head -1'
```

The restored machine has the saved one's memory size and CPUs. Give the
same `--image` (or none), and `--allow` only for a machine that was
saved with a network. Mounts (`-v` of a directory), `--put`, `--get` and
`-p` are the new run's own. Disks (`--disk`, `--data`, named volumes),
the display's devices, `--hypervisor` and `--deterministic` cannot be
used with either option. A snapshot of the base system right after boot
is about 15 MB; restoring it and running `true` takes 66 to 80 ms for the
whole Native AOT process.

## `cslinux run` and the image cache

`cslinux run [options] IMAGE [ARG...]` takes the options above plus
`--entrypoint`, `--as-init` and `-i`, with 512 MiB by default; Ctrl-C
sends the image's stop signal, and SIGKILL 10 s later. With `--as-init`
the program is process 1 of the image's root (its PID namespace), which a
system's own init such as systemd needs; without it an init of cslinux's
is, and the program is a child of it. `cslinux pull IMAGE...`,
`cslinux save -o FILE IMAGE`, `cslinux images` and `cslinux rmi IMAGE...`
work on the image cache.

### The cache, and images from Docker, Podman and Apple's container

cslinux keeps images in a cache of its own, not in another engine's
store: `CSLINUX_IMAGE_CACHE`, else `cs-linux/images` in the user's cache
directory (`$XDG_CACHE_HOME` or `~/.cache` on Linux, `~/Library/Caches`
on macOS, `%LOCALAPPDATA%` on Windows). It holds each image converted
(one EROFS file system and the image's configuration, go-linux's form),
not its layers, so no other engine can read it, and `cslinux save`
writes that converted form, for `--image` and go-linux. The file gets its
name once it is complete, so a save that fails keeps the image that was
there; `-o /dev/stdout` and pipes work too.

Images another engine has come in two ways, both for their linux/arm64
variant only (on an x64 host, pull it with `--platform linux/arm64`):

```sh
# Copied from the engine's API (read-only: nothing is written to the engine)
cslinux pull --from docker myapp:dev      # DOCKER_HOST, else Docker's socket
cslinux pull --from podman myapp:dev      # CONTAINER_HOST, else Podman's socket
cslinux pull --from unix:///run/user/1000/podman/podman.sock myapp:dev

# Or through an archive, as docker load takes one (plain, gzip or zstd)
docker save myapp:dev | cslinux load
podman save --format oci-archive myapp:dev -o myapp.tar && cslinux load -i myapp.tar
container image save --platform linux/arm64 -o myapp.tar myapp:dev && cslinux load -i myapp.tar   # Apple's container

cslinux run myapp:dev
```

Either way the image keeps the names the engine has for it, as
`docker load` keeps them: `cslinux run myapp:dev` and `cslinux images`
find it by them (a name the cache had for another image moves to it).
Docker's socket is `/var/run/docker.sock` (or `~/.docker/run/docker.sock`)
and its named pipe on Windows; Podman's is the user's
(`$XDG_RUNTIME_DIR/podman/podman.sock`), then the system's, on Linux, and
the default machine's on macOS and Windows (where another socket is
used, set `CONTAINER_HOST` to the one `podman machine inspect` shows).
Apple's container has no such API: its `container image save` archive
loads as any other. An engine is reached by
`unix://`, `npipe://` or plain `tcp://` (not TLS or `ssh://`). Docker
contexts other than the default are not read: give their address.
`--image` and `run` also take an archive's path as it is, without names.

With `cslinux dockerd`, `docker load` loads into the same cache.

[Back to the README](../README.md)
