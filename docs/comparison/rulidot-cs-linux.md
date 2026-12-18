# Rulidot and cs-linux

[mayuki/Rulidot](https://github.com/mayuki/Rulidot) runs the same kernel (unkernel's Linux, as WebAssembly)
on .NET, as cs-linux does, and is the fastest .NET host of it so far: the competitor cs-linux has to beat on
speed. This page compares the two where they differ. Speed is measured side by side in [speed.md](speed.md).
The version compared is in the [README](README.md).

## How the kernel and the guest's CPU run

| | Rulidot | cs-linux |
| --- | --- | --- |
| The kernel | unkernel built by Rulidot without kwemu (`kernel/unkernel.wasm`), compiled to CIL by Rulidot's own compiler at start-up or loaded from a saved assembly; optionally precompiled by crossgen2 (ReadyToRun) | unkernel's release kernel (with kwemu), translated to C# by wasm2cs when LinuxWasm2Cs is built, and compiled by Roslyn; NativeAOT by default |
| The guest's CPU | an engine of its own in C# (`kernel/cpu`) in kwemu's place: guest code is translated to x64 or arm64 machine code the first time it runs (0.35 µs an instruction), to CIL where no machine code can be made, and an interpreter of every instruction behind them | kwemu (the kernel's own AArch64 interpreter, translated with the kernel); `--jit=block` (the CLI's default) translates a block after 16 runs on kwemu (x64 or arm64 machine code; IL where the host has no back end and the runtime has dynamic code), `--jit` compiles hot regions through WebAssembly to IL |
| What runs as machine code | almost every instruction: integer, atomics and exclusives, scalar and vector floating point, AdvSIMD, the crypto extensions (165 of 28.8 G instructions of the SDK workload were interpreted) | integer, LSE atomics and exclusives, scalar and vector floating point, AdvSIMD and the crypto extensions (on x64 hosts the rarer SIMD forms through C# helpers); a non-default FPCR, system instructions, faults and system calls go back to kwemu |
| Host back ends | x64 (Linux, Windows), arm64 (first stage, run on Windows on Arm and emulators), CIL anywhere | x64 (Linux, Windows), arm64 (Linux, Windows, macOS on Apple silicon outside virtual machines); IL elsewhere when the runtime has dynamic code, otherwise (macOS x64 under NativeAOT) kwemu interprets. `--hypervisor` runs guest user code in Hypervisor.framework on Apple silicon. Per host: [compatibility.md](../compatibility.md#hosts) |
| Several guest CPUs | ✅ `--cpus N` (the SMP kernel, an engine per CPU); not under Native AOT, where the kernel is linked in once | ✅ `--cpus N` / `MachineConfig.Cpus` (the SMP kernel, an instance per CPU, Native AOT included); `--jit=block` translates on every CPU (a block JIT per CPU, cross-CPU code changes through IC IVAU, barriers for the host) |
| Correctness checks | instruction-by-instruction differential tests against Unicorn (tens of millions of random cases); host instructions counted to compare changes | `CSLINUX_BBJIT_VERIFY` shadow runs (each region, or sampled in normal runs, against kwemu with memory; kwemu's result kept), divergence bundles that `scripts/bbjit-repro.py` turns into a standalone guest repro; end-to-end tests |
| The host process | .NET runtime with its JIT (the kernel is CIL made at run time) | one NativeAOT binary (no runtime needed) |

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
| OCI images, Docker Engine API | ✅ `Rulidot.Containers`, `rulic`, a daemon (API 1.44; Testcontainers, Aspire) | ✅ `OciImage`, `cslinux run`, `cslinux dockerd` (API 1.47) |
| Distribution images | ✅ Alpine, Debian (downloaded on first use) | ✅ `--distro` (a file) |
| Display | virtio-gpu (3D through virglrenderer on Windows), a Wayland compositor, a Windows desktop app | kwfb framebuffer, a built-in web viewer (`--display`) |
| Snapshots | ✅ to a file, resumed in another process | ✅ `SnapshotAsync` / `Restore` |
| Free page reporting (balloon) | ✅ continuous: a kernel built with `virtio_balloon`, whose free page reporting the host discards | ✅ at trims: `TrimMemoryAsync` / `--trim <seconds>` discard the pages free at a park point (the release kernel has no `virtio_balloon`), pausing the guest a few milliseconds |
| Host programs as guest commands | ✅ host commands (kwcmd) | ✅ `HostProgram` |
| License | MIT (kernel and CPU engine GPL-2.0) | MIT (kernel package GPL-2.0-only) |
