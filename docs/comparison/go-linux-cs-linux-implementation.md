# go-linux and cs-linux: implementation

How each does it, in short. What each can do is in [go-linux-cs-linux-features.md](go-linux-cs-linux-features.md); the versions compared are in the [README](README.md). cs-linux's engines are described in full in [docs/speed.md](../speed.md).

cs-linux is a port of go-linux: where a row says "the same", the C# follows the Go code's design and wire formats.

## The kernel

| | go-linux | cs-linux |
| --- | --- | --- |
| Source | unkernel's SMP `vmlinux`, built from source as wasm64 by linux-wasm (since `#34`; the UP kernel before); since `#45` from unkernel's branch `x86-exp`, whose kwemu runs x86-64 programs too | unkernel's UP and SMP `vmlinux`, built from source as wasm64 in linuxwasm2cs (since LinuxWasm2Cs 0.20.0, #271; before, the release's `unkernel-up.wasm` and `unkernel-smp.wasm`) |
| Translated by | wasm2go, in linux-wasm's CI → Go module `linuxwasm2go` (v0.5.0; 426 MiB of Go and assembly in v0.4.0) | wasm2cs, in linuxwasm2cs → NuGet package `LinuxWasm2Cs` (67 MB of C# UP, 90 MB SMP since 0.22.0, #353) |
| Hooks for the JIT | linux-wasm's `kwslots` rewrites the wasm: `kw_run`, the TLB flushes and, since `#45`, `kw_x64_run` and `kw_x64_code_written` go through table slots | no rewrite: wasm2cs's `--table-calls` makes the same slots while translating |
| What the app fetches | Go source, compiled by the app's `go build` | compiled IL (120 MB package with ReadyToRun for linux-x64 and linux-arm64 inside), so cs-linux builds in seconds |
| initramfs, command line | custom sections, embedded | the same |

## Host side

| | go-linux | cs-linux |
| --- | --- | --- |
| Kernel tasks | a coroutine (`iter.Pull`) per kernel stack | an OS thread per kernel stack, handed the right to run by a semaphore (pooled, idle ones exit after 2 s (#305); pinned to the waker's CPU on Linux) |
| Stopping | stacks unwound by a panic; a step limit interrupts loops | threads unwound by an exception; the kernel's loop-header interrupt check stops busy loops |
| IRQs | atomic word copied in at clock, poll and yield | the same idea |
| Guest memory | reserved, grown, guard pages turn faults into traps | reserved, grown, bounds checks off behind a guard region (a fault ends the process) |
| WASI imports | console fds, `initrd` preopen, clock, `poll_oneoff` idle wait, crypto random | the same |
| Block devices | synchronous `submit` | the same |
| Commands in the guest | `kwtty` session protocol on vsock 1022 | the same protocol (pipes and pty) |
| Network | user-mode TCP/IP stack (10.0.2.0/24, DHCP, DNS) with egress rules | a port of it (async tasks instead of goroutines) |
| vsock | virtio-vsock packets with credit control | a port |
| Host ↔ guest ports | `Dial` / `Publish` through a forwarding helper on vsock 1018 | the same, with the same helper |
| Shared folders | 9P2000.L server on vsock 564, confined by `os.Root` | a port; confinement by walking from a descriptor of the root one name at a time and refusing symlinks (`openat` and the `*at` calls on Linux #343 and macOS #351, `NtCreateFile` relative to a handle on Windows #368); qids are path hashes |
| Guest file API | a helper process answering file calls over vsock | BusyBox commands run through the session; moves, symbolic links and hard links are system calls of the host-program helper, kept running in the guest from their first use (#332) |
| Copying files | the helper's `copy` role; `docker cp` from a container streams the archive as it is made (`#11`), flushing each write (`#29`) | the guest's `tar` and `cat`; `docker cp` from a container streams the archive as it is made too, flushing each write |
| Host programs | arm64 Go helper registered with binfmt_misc, served over vsock 1019 | the same wire protocol; the helper is go-linux's source with `scripts/hostprog/first.patch` (`GuestCommand.AsInit`), built by `scripts/hostprog/build.sh` (#341) |
| Snapshots | stop by IRQ, save only pages in use, resume at `kw_resume`; a restore maps a fresh reservation and instantiates with `NewFromSnapshot`, without the kernel's data segments (`#16`); the first restore writes the memory to an image file that every restore maps copy-on-write (`#31`) | the same (also for the SMP kernel); own file format checked against the kernel's digest; a restore of the UP kernel instantiates with `InstanceInit.Resume`, without the data segments (the SMP kernel's CPU 0 still initialises its image, which the snapshot then replaces); from the second restore of a snapshot on, its pages are an unlinked temporary file in 64 KiB-aligned chunks (a boot template's form) that each machine maps privately |
| OCI images | registry client, layers flattened to uncompressed EROFS, overlay root, PID namespace by the helper's `init` | a port (System.Formats.Tar, .NET's zstd); byte-for-byte the same EROFS |
| Distribution images | the image is the first disk; the initramfs pivots into it | the same |
| Machines on one network | names → 198.18.0.0/15, TCP between members | a port |
| Docker Engine API | `net/http` with connection hijacking | its own HTTP/1.1 server (Kestrel cannot hijack without `Upgrade`) |

## Guest CPU

Both run the guest's arm64 code with kwemu, the kernel's built-in interpreter, unless a JIT takes over. go-linux's kernel runs x86-64 code with kwemu as well (`#45`), and its BasicBlockJIT translates that code too (`#47`).

| | go-linux | cs-linux |
| --- | --- | --- |
| Interpreter | kwemu, compiled by Go (assembly through gcasm) | kwemu, compiled by NativeAOT or ReadyToRun (with plain JIT, MinOpts makes it ~1.6× slower) |
| RegionJIT (kwemu's wasm regions) | compiled to arm64 | compiled to IL (`DynamicMethod`); needs a runtime with dynamic code, so not under NativeAOT |
| BasicBlockJIT | guest arm64 blocks → host arm64 or, since v0.3.0 (`#39`), x64 machine code (SSE for vector and floating point code, AES-NI, PCLMULQDQ and the SHA extensions where the host has them, `#43`), on Linux and macOS; every block verified on its machine code; the code in a ring of 32 MiB chunks, the oldest emptied when the bound is reached. A block is translated at its first run on arm64 hosts and at its fourth on x64 ones, later in a page whose content keeps changing; translations are kept by the content of their virtual page (up to 64 versions of each) and run again in any process that has that content at that address (`#49`), told since v0.4.1 by comparing the page with a copy of the code instead of by a 64-bit hash (`#52`; the copies count against `CPU.CodeMemoryBytes`). With several CPUs (`#34`): a translator per CPU, exclusives as compare-and-swap in Go, the pages of IC IVAU in a log each CPU catches up on at ISB and `kw_run`. x86-64 guest blocks are lowered to the same translator (`#47`) | guest arm64 regions (up to 32 blocks, a loop taken into the region of the block that ends it, #272) → host x64 or arm64 machine code, a first tier running the decoded instructions until it is ready (#241); Linux and Windows x64, Linux, Windows and macOS arm64; IL where the runtime has dynamic code. A block is translated at its fourth run on x64 hosts and its eighth on arm64 ones; with one CPU, translations are kept by address and guest physical page, and run again when that page is mapped there again and its code is unchanged; the code in one arena, dropped whole when it reaches its bound (`MachineConfig.JitCodeBytes`, #412) |
| Guest flags on x64 hosts | NZCV kept in the form LAHF and SETO give; flags set anew before anything can read them are not stored (`#48`) | the operands of the last instruction that set them, made into the host's flags or NZCV where they are read; a condition right after a compare is one Jcc. FPSR's exception flags are the host's own (MXCSR), moved at each entry to and exit from translated code (#414) |
| Translated | integers, loads/stores, scalar FP, logical SIMD; vector arithmetic, LSE atomics and the like are interpreted | integers, loads/stores, scalar FP, most AdvSIMD, AES/SHA/CRC32, atomics (CASP is interpreted), reads of CNTVCT_EL0; other system instructions are interpreted. On x64 hosts fused multiply-add and square root are FMA3 and SSE (#414), and AES, PMULL, SHA and CRC32 are AES-NI, PCLMULQDQ, SHA-NI and SSE where the host has them (#413), C# otherwise |
| Memory accesses | software TLB, per-register page cache | software TLB inline, per-register page cache in loops, grouped accesses; a data address's top byte is ignored, as arm64 does (#353); the look-up tables start as untouched zero pages (#386) |
| Linking | link slots, undone through a ring on flushes | slots checked against a per-page generation (no unlinking) |
| Safety | the machine code is verified before it runs | the same (an x64 and an arm64 verifier); W^X arena |
| Default | off (library option only) | CLI: `--jit=block`; library: off |
| Hypervisor | ― | `--hypervisor` (arm64 hosts, up to 15 CPUs, #219): guest user code runs unchanged in a Hypervisor.framework (macOS) or KVM (Linux, `/dev/kvm` ioctls, no in-kernel interrupt controller) vCPU, one code path above both; the kernel stays in wasm |
| Host processes | ― | opt-in `MachineConfig.DirectExecution` / `--direct` (arm64 Linux, #345): `DirectCpu` in `kw_run`'s slot; a process per guest address space (and guest CPU, #358) with a small stub, whose system calls (seccomp) and page faults arrive as signals; code pages kept apart from the JIT's (#366) |
| Own interpreter for `--jit=none` | ― | the CLI's default since #355, opt-in in the library with `CSLINUX_INTERP=decoded` (#306), on one CPU: the block JIT's 16-byte decoded forms, each ending in a jump of its own to the next (#324); kwemu runs what has no form |
| Engine process | ― | `--sandbox` (Linux, #339; the default of `cslinux run`, #367): the engine in a second process of the same executable, locked by Landlock (applied by a small launcher) and seccomp; vsock packets, Ethernet frames, console output and disk sectors go over a socket, which the threads that wait read themselves (#354); with `CSLINUX_DIRECT=1` the program that forks the guest's processes starts before the filter is on (#382) |
| Snapshots | JIT code not saved | the same |
