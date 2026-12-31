# kakuji and cs-linux

[nwtgck/kakuji](https://github.com/nwtgck/kakuji) runs Linux in an unprivileged process too, but not on
unkernel: it builds its own Linux (arm64) and translates the linked kernel to safe Rust at build time, and runs
the guest's user code on a software CPU of its own. It is written in Rust and is the most complete of the
three tools outside the CPU (block devices, kernel modules, eBPF, WireGuard, systemd). This page compares it
with cs-linux where they differ. Speed is measured side by side in [speed.md](speed.md). The version compared
is in the [README](README.md).

## How the kernel and the guest's CPU run

| | kakuji | cs-linux |
| --- | --- | --- |
| The kernel | Linux 7.4 since v0.5.0 (7.3 before; stable, its own patches: shutdown, share watches, software perf events, fewer sysfs and VT steps at boot since v0.3.0) built for a virtual arm64 board (`kernel/board.dtsi`, with EL2 and KVM variants since ad5c438, virtio-mmio devices, PL011, PSCI), then the linked kernel image translated to safe Rust at build time (`tools/kernel-build`) and compiled into the `kakuji` executable | unkernel's kernel (Linux 7.3 as WebAssembly, `arch/wasm`; since LinuxWasm2Cs 0.20.0 built from unkernel's source as wasm64 by linuxwasm2cs), translated to C# by wasm2cs (LinuxWasm2Cs) and compiled by Roslyn into the NativeAOT executable |
| The guest's CPU | an AArch64 interpreter in safe Rust with a decoded-instruction cache (`src/machine/cpu`): no machine code is generated at run time. Since v0.5.0 `kakuji run` prefers the host's hypervisor on Apple silicon (below) | kwemu (the kernel's own interpreter) and `--jit=block` (the CLI's default: x64 or arm64 machine code, each translation verified before it runs); the CLI's `--jit=none` on one CPU runs an interpreter of decoded instructions of cs-linux's own (#355); opt-in on Linux arm64, `CSLINUX_DIRECT=1` runs guest code unchanged in host processes (#345) |
| Guest CPUs | one (`--host-cpus` limits host threads; parallel execution not yet) | `--cpus N` (the SMP kernel, an instance per CPU); a fraction such as `--cpus 1.5` limits the processor time (#410) |
| Guest code in the host's hypervisor | ✅ since v0.2.0: opt-in `--host-kvm` on Linux arm64, a separate CPU worker on crosvm's KVM crates; since v0.3.0 also opt-in `--host-hvf` on Apple silicon with macOS 15 or later (Hypervisor.framework; since v0.3.1 it takes the kernel's writes to the debug lock registers at boot; since v0.4.0 network input for the guest interrupts the running vCPU, instead of waiting for a check every 4 ms). Since v0.5.0 `kakuji run` uses Hypervisor.framework by default where it is available, and the software CPU where it is not; `--host-hvf` requires it and `--no-host-hvf` turns it off. Elsewhere, and for `kakuji container`, the software CPU stays the default, and an explicit `--host-kvm` or `--host-hvf` that the host cannot give fails instead of running on another CPU | ✅ opt-in `--hypervisor`: Hypervisor.framework on Apple silicon, KVM on Linux arm64 (`/dev/kvm` ioctls from the .NET process, no VMM crates); the kernel stays in wasm, and a host without one says why and runs by `--jit` |
| Virtualization inside the guest | ✅ since v0.2.0: `--kvm` gives the software CPU ARM's virtualization extensions (EL2), so the guest kernel makes its own `/dev/kvm` without the host's (one CPU, GICv2 for an inner Linux; kakuji inside kakuji) | ― none (unkernel's kernel has no KVM) |
| Hosts | Linux arm64 and x64 (static musl), macOS arm64; Windows x64 and arm64 since v0.2.0: local images only (`run`, `prepare`), no registries, container commands, PTYs, host mounts, external network, Control, GUI or VNC | Linux, macOS, Windows; x64 and arm64 (6 release targets) |

## Memory

| | kakuji | cs-linux |
| --- | --- | --- |
| Allocation | on demand in 256 KiB regions; a region never written reads as zeros from one static page, or, since v0.3.0, as the executable's own copy of the kernel | on demand: a reservation of the guest's memory whose host pages are taken at the first touch |
| Free memory back to the host | ✅ continuous: `virtio-balloon` with `VIRTIO_BALLOON_F_REPORTING` alone (no inflation), the kernel reports free blocks of 2^6 pages (256 KiB, `page_reporting.page_reporting_order=6`) 500 ms after they come free, with small per-CPU free lists (`vm.percpu_pagelist_high_fraction=2048`) so the buddy allocator coalesces them; the host drops whole 256 KiB regions | 🟡 the host side is the same (a free page reporting balloon, on by default, kakuji's order and delay; `--no-free-page-reporting` turns it off), but the release kernel has no `virtio_balloon` driver yet, so today memory goes back at trims: `TrimMemoryAsync` / `--trim <seconds>` discard the pages free at a park point, pausing the guest a few milliseconds |
| Tested | a release test checks host PSS (`smaps_rollup`) of idle shells (one ≤ 136 MiB, four ≤ 480 MiB at `--memory 4G`) and that unmapping 64 MiB in the guest leaves under 8 MiB behind | `TrimTests`; the balloon's in [cpus-and-memory.md](../cpus-and-memory.md) |
| Disk space | sparse temporary disk; freed blocks punched back on Linux hosts; since v0.3.0 `--disk-fs tmpfs` keeps the changes in guest memory instead | images read-only under an in-memory overlay; persistent `--data` and volumes are files |

Measured on 2026-12-19 (4-core x64 cloud container, `alpine:3.22`, 1 GiB of guest memory, the PSS of the
tool's whole process tree): the guest writes 256 MiB of random data to `/dev/shm` and deletes it.

| | idle | written | 1 s after the delete | 10 s after |
| --- | --- | --- | --- | --- |
| kakuji v0.1.0 | 70 MiB | 328 MiB | 72 MiB | 72 MiB |
| cs-linux (release kernel) | 101 MiB | 359 MiB | 360 MiB | 371 MiB |
| cs-linux `--trim 2` | 101 MiB | 358 MiB | 102 MiB | 112 MiB |
| cs-linux, the release's commit built with `virtio_balloon` (not released; .NET JIT build, hence the higher base) | 143 MiB | 401 MiB | 146 MiB | 158 MiB |

## Isolation and features

| | kakuji | cs-linux |
| --- | --- | --- |
| Host process | a launcher and Linux workers; on Linux each worker gets Landlock and seccomp when available | one process by default; guest memory is a guarded reservation, generated code W^X and verified. `--sandbox` (Linux): the engine in a second process with Landlock and seccomp, and no start without them (#339); `cslinux run` does so by default, and where the host cannot it says so and runs without (#367) |
| Network | outbound denied by default; `--allow-net` names destinations (a name, IPv4 address or CIDR, with an optional port), for TCP and, since v0.4.0, UDP; since v0.4.0 `--allow-tcp` and `--allow-udp` grant one protocol, `*.example.com` covers one level of subdomains and `**.example.com` any depth, and `**` is every destination; `--port` forwards TCP/UDP both ways | nothing unless `--allow` names it, for TCP and UDP alike: a rule has no protocol (the `Permit` and `Connect` delegates see it), `*.example.com` covers any depth, and `*` is every destination; `--deny` wins over `--allow`; private addresses need `--allow-private-ip`; `-p` publishes ports |
| Outbound UDP datagrams | since v0.4.0 up to 65,503 bytes from the guest and 65,507 bytes in reply; 64 flows, 60 s idle | up to what fits the guest's MTU of 1,500 bytes, as IP fragments are not supported; 256 flows, 120 s idle |
| Images | Docker archives (plain, gzip, zstd), registries, prepared `.kakuji` images, raw ext4/Btrfs (`--in-place`), `kakuji container` (run, ps, exec, cp, stop, build, pull, images, rmi, save, load) | OCI images (`cslinux run`, `pull --from`, `load`), a Docker Engine API (`cslinux dockerd`), `--distro alpine` / `debian` |
| Host directories | host edits reach the guest's inotify on Linux hosts and, since v0.3.0, macOS; files belong to guest root, and since v0.3.0 on Linux hosts a file or directory the guest made shows the user who made it, for the run | 9P: a host edit shows within about a second, without an inotify event; every file shows as uid and gid 1000 |
| Startup options | `--minimal-devices` (v0.3.0) skips `/dev/tty1`-`tty63` and the virtual Wi-Fi radios; an archive's layers are extracted while Linux boots | the kernel has neither device; boot templates skip the boot itself; an image is converted before the machine starts, once |
| Control | JSON-RPC 2.0 over stdio, a Unix socket, TCP or HTTP: exec, files, sockets, process inspection, events | the library API (`Machine.ExecAsync`, files, snapshots), `cslinux exec` through `dockerd` |
| Kernel features | modules (`insmod`), eBPF, namespaces and cgroups, WireGuard, mac80211_hwsim, TAP, netem, VLAN, macvlan and ipvlan, Btrfs, SquashFS, LVM, LUKS, Device Mapper (with `dust` and `delay` since v0.3.0), FUSE, fanotify, binfmt_misc, systemd as PID 1, runc | unkernel's kernel config: namespaces and cgroups, FUSE, overlayfs; since #353 the SMP kernel (`--cpus 2` or more) also has BPF system calls, Binder, DMA-BUF heaps, IPv6 and uinput, enough to boot Android 14; no modules (see [compatibility.md](../compatibility.md)) |
| Display | since v0.5.0 `--gui` (Linux and macOS hosts) brings the Wayland display itself (v0.5.0: wland's relay from the guest's initramfs and wland's page; `develop` since 9bf8efa: a Wayland server of its own in Rust and a page of its own in plain JavaScript, windows drawn with Canvas 2D), so an ordinary image needs only the app; each window in a browser page, with sound, the host's input method and plain-text clipboard, reconnecting without closing the app, and an outline while a window is resized. `--vnc` serves the same apps to a VNC client instead (`--vnc-password-file`; mouse and US keyboard, no sound or clipboard). `--display-size` and `--display-density` (1 to 4) set the size and the pixel density of either. No X11-only apps | `--display` (framebuffer, virtio-gpu, WebGL through virgl, VA-API, per-window Wayland with `--display=window`, for images that have wland's relay, such as unkernel's Debian; it follows the browser's pixel density, and has the input method and clipboard of wland's page), sound with `--sound`; `--display-vnc` shows a guest's own VNC server in the page. No VNC server on the host and no option for the density |
| Snapshots | ― none | ✅ `SnapshotAsync` / `Restore`, kept in a file and resumed in another process (`cslinux --save-snapshot` / `--restore`) |
| Observability | `--event-log` (denied lookups and connections, UDP datagrams too since v0.4.0; worker protections; unsupported syscalls on the software CPU only; the CPU chosen on Apple silicon since v0.5.0), `--profile` (time in Linux, user space, idle); since v0.5.0 `--show-policy` (text or JSON) before a command lists the host files, addresses and devices it may use, without running it | `--stats`, divergence bundles for the block JIT; `cslinux info` says which host-dependent features work here, not what a command would access |
| License | MIT (the executable as a whole GPL-2.0-only: it carries the kernel) | MIT (kernel package GPL-2.0-only) |
