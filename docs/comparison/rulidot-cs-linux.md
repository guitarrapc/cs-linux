# Rulidot and cs-linux

[mayuki/Rulidot](https://github.com/mayuki/Rulidot) runs the same kernel (unkernel's Linux, as WebAssembly)
on .NET, as cs-linux does, and is the fastest .NET host of it so far: the competitor cs-linux has to beat on
speed. This page compares the two where they differ. Speed is measured side by side in [speed.md](speed.md).
The version compared is in the [README](README.md).

## How the kernel and the guest's CPU run

| | Rulidot | cs-linux |
| --- | --- | --- |
| The kernel | unkernel built by Rulidot without kwemu (`kernel/unkernel.wasm`), compiled to CIL by Rulidot's own compiler at start-up or loaded from a saved assembly; optionally precompiled by crossgen2 (ReadyToRun). Since `#58`/`#59` `rulidot` and `rulic` also ship as Native AOT executables with the kernel (UP and SMP) linked in, with static PGO (`#60`) | unkernel's release kernel (with kwemu), translated to C# by wasm2cs when LinuxWasm2Cs is built, and compiled by Roslyn; NativeAOT by default |
| The guest's CPU | an engine of its own in C# (`kernel/cpu`) in kwemu's place: guest code is translated to x64 or arm64 machine code the first time it runs (0.35 µs an instruction), to CIL where no machine code can be made, and an interpreter of every instruction behind them (a decoded form per instruction, each form a method that jumps to the next; since `#73` with forms for SHA-256, rotations, LD1/ST1 and REV) | kwemu (the kernel's own AArch64 interpreter, translated with the kernel); `--jit=block` (the CLI's default) translates a block after 4 runs (8 on arm64 hosts; 16 for IL) on its first tier and kwemu (x64 or arm64 machine code; IL where the host has no back end and the runtime has dynamic code), `--jit` compiles hot regions through WebAssembly to IL |
| What runs as machine code | almost every instruction: integer, atomics and exclusives, scalar and vector floating point, AdvSIMD, the crypto extensions (165 of 28.8 G instructions of the SDK workload were interpreted) | integer, LSE atomics and exclusives, scalar and vector floating point, AdvSIMD and the crypto extensions (on x64 hosts the rarer SIMD forms through C# helpers); a non-default FPCR, system instructions, faults and system calls go back to kwemu |
| Host back ends | x64 (Linux, Windows), arm64 (Linux, Windows, and macOS since `#19`), CIL anywhere | x64 (Linux, Windows), arm64 (Linux, Windows, macOS on Apple silicon outside virtual machines); IL elsewhere when the runtime has dynamic code, otherwise (macOS x64 under NativeAOT) kwemu interprets. `--hypervisor` runs guest user code in Hypervisor.framework on Apple silicon. Per host: [compatibility.md](../compatibility.md#hosts) |
| Several guest CPUs | ✅ `--cpus N` (up to 16; the SMP kernel, an engine per CPU, the CPUs on one compiled module since `#33`), under Native AOT too | ✅ `--cpus N` / `MachineConfig.Cpus` (the SMP kernel, an instance per CPU, Native AOT included); `--jit=block` translates on every CPU (a block JIT per CPU, cross-CPU code changes through IC IVAU, barriers for the host) |
| Correctness checks | instruction-by-instruction differential tests against Unicorn (tens of millions of random cases); host instructions counted to compare changes | `CSLINUX_BBJIT_VERIFY` shadow runs (each region, or sampled in normal runs, against kwemu with memory; kwemu's result kept), divergence bundles that `scripts/bbjit-repro.py` turns into a standalone guest repro; end-to-end tests |
| Guest code in the host's hypervisor | ✅ opt-in `--hypervisor`: WHP on Windows x64 and arm64, KVM on Linux x64, Hypervisor.framework on Apple silicon (unchanged AArch64 guest code where the host is arm64), `latency` / `efficiency` modes. On macOS the efficiency mode gives each guest thread a vCPU of its own (lanes, `#65`) and runs the code between system calls on its own engine for up to 16,384 instructions before entering the VM (`#69`): a system call 0.12 µs | ✅ opt-in `--hypervisor` on Apple silicon only: the guest's user code runs unchanged at EL0 of a Hypervisor.framework vCPU, the kernel stays in wasm (up to 15 CPUs, not with `--deterministic`; per-address-space EL0 page tables with ASIDs); every system call and fault is a VM exit |
| The host process | the .NET runtime with its JIT (the kernel CIL made at run time or loaded from a saved assembly), or a Native AOT executable with the kernel linked in (Linux x64/arm64, macOS Apple silicon, Windows x64/arm64); the kernel is instantiated through a binding its compiler generates, without reflection (`#63`), and a machine's host threads are kept for the process's next machine (`#67`); since `#74` the executable leaves the kernel's compiler out (1.8 MB smaller, 0.7 ms less at start) | one NativeAOT binary (no runtime needed), released for 6 targets (Linux, macOS, Windows; x64 and arm64), with static PGO |

## Where Rulidot's speed comes from

What Rulidot does for speed (its [guest-cpu-engine.md](https://github.com/mayuki/Rulidot/blob/main/docs/guest-cpu-engine.md)),
and whether cs-linux takes it up. Taken up only where it keeps what cs-linux holds to: results that match
kwemu's, the checks in [Isolation and safety](#isolation-and-safety), and one Native AOT binary.

| | Rulidot | cs-linux | For cs-linux |
| --- | --- | --- | --- |
| Interpreter | its own: a 16-byte decoded form per instruction (fields taken out once, the form chosen by what register 31 is), a page's forms kept by the page; no call in the loop, and it goes on from page to page itself (calls of the interpreter 818 M → 1.9 M) | kwemu, the kernel's own interpreter (Wasm translated to C#); the block JIT's first tier decodes every instruction at every run | 🟡 in progress: the first tier on decoded forms (checked against the instruction's word at every run, so changed code needs no invalidation), going on from block to block without the dispatcher; then as the interpreter of `--jit=none` once it is faster than kwemu |
| Interpreter dispatch | each form a method that ends in a tail call of the next (no `switch`; NZCV in a register; 3 ns → under 2 ns an instruction), checked at start-up that the compiler made jumps of the calls | one `switch` | to measure after the forms, under Native AOT |
| FP, SIMD and crypto when interpreted | the host's arithmetic where the result is exact (else soft-float), `Vector128` for integer vectors, SHA-256 rounds as pairs | kwemu: soft-float and lanes in Wasm | the first tier uses the block JIT's helpers (`SimdFp`, `BlockOps`) |
| When code is translated | at its first run, 0.25–0.35 µs an instruction, on the guest's thread | after 4 runs (8 on arm64), on worker threads; each region checked by the verifier first | kept: 2 runs was 6% slower on an M4, and the verifier stays |
| Guest memory in generated code | a TLB look-up of 7 instructions; no checks of the code it makes | 8 instructions and a Spectre-safe address forming; each region verified | kept (safety) |
| Guest registers in host registers | chosen per address space by what it runs (Node.js 3.5% fewer instructions) | a fixed map | small: swaps in the fixed map measured −1% |
| Guest code in the host's hypervisor | KVM, WHP and Hypervisor.framework | Hypervisor.framework | KVM and WHP possible later, opt-in |
| Start of a container | resumed from a template snapshot, its pages written ahead (`#77`): `true` in 0.07–0.10 s | a cold boot each time: 0.15 s | template snapshots for `cslinux run` and `dockerd` (Snapshot/Restore is there, about 20 ms) |
| Native AOT | static PGO (`aot-pgo.mibc`), x86-64-v3 | static PGO (`pgo/cslinux.mibc`), x86-64-v3 | done |

## Isolation and safety

| | Rulidot | cs-linux |
| --- | --- | --- |
| Guest memory | 8 GiB reserved behind it, accesses unchecked by default (`--checked-memory` checks them) | a guarded reservation (4 GiB + guard pages), faults trapped |
| Generated machine code | written by the engine; no verifier or W^X documented | W^X arena (one memory mapped twice), Spectre v1 address forming (a guest page's host address plus the offset in the page); each translation's machine code (arm64 and x64) is checked before it runs (instructions, branch targets, memory accesses, no host address reaching the guest) |
| Network | a user-mode NAT to anything by default (`--no-net` turns it off) | nothing unless `--allow` names it; rules judged per connection |
| Host files | 9p over vsock, read-write or read-only | 9p, confined (no `..` or symbolic link out) |

## Features beside the CPU

| Feature | Rulidot | cs-linux |
| --- | --- | --- |
| OCI images, Docker Engine API | ✅ `Rulidot.Containers`, `rulic` (volumes, bind mounts, tmpfs, `cp`, DNS networks, health checks, restart policies), a daemon (API 1.48 over a Unix socket, a Windows named pipe or TCP); in-process Aspire (`UseRulidotContainers()`) and Testcontainers integrations; a container's start loads no OpenSSL and no JSON serializer (`#62`) | ✅ `OciImage`, `cslinux run`, `cslinux dockerd` (API 1.47), named volumes (`-v NAME:PATH`, `docker volume`, compose `volumes:`), images loaded from Docker or Podman (`cslinux pull --from`, `cslinux load`, `docker load`). No Aspire or Testcontainers package |
| Distribution images | ✅ Alpine, Debian (downloaded on first use), a persistent `/data` disk | ✅ `--distro alpine` / `debian` (downloaded once from unkernel's release) or a file; `--data <file>`, a persistent data disk where the distribution's changes are kept |
| Display | virtio-gpu with software 2D KMS, a C# Wayland compositor whose apps are windows of a desktop app (Avalonia on Windows, Linux and macOS; WPF on Windows); 3D OpenGL through virglrenderer on Windows | a web page cslinux serves (`--display`): the kwfb framebuffer and evdev input, a virtio-gpu with KMS (`--gpu`), the guest's GL run on the browser's WebGL2 through virglrenderer compiled to wasm (`--gl`, any host OS), VA-API video decoded by the page's WebCodecs (`--va`), and each Wayland app as a window of its own in the page (`--display=window`). See [display.md](../display.md) |
| Sound | 🟡 `#64`: kwsnd (ALSA `hw:0,0`, OSS `/dev/dsp`; 8/16-bit, 1–2 channels, 8–48 kHz, one stream at a time) on the host's speakers and microphone (`Rulidot.Audio`: WASAPI, AudioQueue, PulseAudio, ALSA), WAV files or C# sinks and sources; snapshots keep the streams | 🟡 `--sound`: the same kwsnd card, playback only, played by the display's page (needs `--display`); no microphone, no host audio device |
| Deterministic runs | ― not documented | ✅ `--deterministic`, `--record`, `--replay`: virtual time, seeded randomness, host events only at the guest's idles; a recording replays instruction for instruction |
| Snapshots | ✅ to a file, resumed in another process; a file's chunks, and since `#66` an in-process snapshot's (a `memfd` on Linux), are mapped into the restored memory, not copied; restore to `/bin/true` about 9 ms in its Native AOT executable (its numbers, `#67`); since `#77` a container resumed from a template has the pages its command will write (recorded by the template's first run) written ahead of it on another thread | ✅ `SnapshotAsync` / `Restore` (pages copied into the new memory; the UP kernel's instance skips its data segments); restore to `true`'s answer about 20 ms (.NET JIT, a 4-core cloud container) |
| Free page reporting (balloon) | ✅ continuous: a kernel built with `virtio_balloon`, whose free page reporting the host discards | 🟡 the same balloon on the host side (on by default, 256 KiB blocks as kakuji), but the release kernel has no `virtio_balloon` driver yet ([#235](https://github.com/guitarrapc/cs-linux/issues/235)); until then at trims: `TrimMemoryAsync` / `--trim <seconds>` discard the pages free at a park point, pausing the guest a few milliseconds |
| Host programs as guest commands | ✅ host commands (kwcmd), C# file systems served over 9P, managed character devices (`/dev/*`) | ✅ `HostProgram` (no file systems or devices of C#) |
| License | MIT (kernel and CPU engine GPL-2.0) | MIT (kernel package GPL-2.0-only) |
