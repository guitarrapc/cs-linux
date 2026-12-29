# What cs-linux runs

What cs-linux runs today and what it does not: on which hosts and with which back end of the
guest's CPU, which guest programs have been run and how they are checked, and the limits known so
far. The options named here are in [cli.md](cli.md#options); how the JITs work is in
[speed.md](speed.md).

## Hosts

The guest's CPU is kwemu, the kernel's own AArch64 interpreter, everywhere. The JITs take over
from it where the host allows them:

| Host | NativeAOT binary (`cslinux`) | `--jit=block` under NativeAOT | `--jit=block` on the .NET runtime | `--jit` (Region) | `--hypervisor` | Checked |
| --- | --- | --- | --- | --- | --- | --- |
| Linux x64 | ✅ | ✅ x64 machine code | ✅ x64 machine code, IL for blocks it refuses (one CPU) | ✅ .NET runtime only | ― | CI (`dotnet test`, smoke test, JIT tests), compat and runtime builds |
| Windows x64 | ✅ | ✅ x64 machine code | ✅ as on Linux | ✅ .NET runtime only | ― | CI (NativeAOT, `--jit=block`), by hand |
| Linux arm64 | ✅ | ✅ arm64 machine code | ✅ arm64 machine code, IL for blocks it refuses (one CPU) | ✅ .NET runtime only | ✅ KVM, with `/dev/kvm` | CI (NativeAOT, JIT tests), compat and runtime builds; KVM by hand (no `/dev/kvm` on CI) |
| Windows arm64 | ✅ | ✅ arm64 machine code | ✅ as on Linux | ✅ .NET runtime only | ― | CI (NativeAOT, `--jit=block`) |
| macOS arm64 | ✅ | ✅ arm64 machine code where threads can switch MAP_JIT memory between writable and executable (Apple silicon Macs); interpreted in macOS virtual machines, which cannot | 🟡 IL only (CoreCLR's own MAP_JIT code rules the native back end out) | ✅ .NET runtime only | ✅ Hypervisor.framework | release smoke test, by hand on an M4 Mac mini |
| macOS x64 | ✅ | ❌ interpreted (no back end writes x64 code on macOS) | 🟡 IL only | ✅ .NET runtime only | ― | release smoke test |

- **Machine code.** The block JIT writes x64 code on Linux and Windows x64 (the processor needs
  LZCNT) and arm64 code on Linux, Windows and macOS arm64. The x64 binaries are built for
  x86-64-v3 (AVX2, BMI1/2, FMA); `-p:IlcInstructionSet=x86-64-v2` builds for older processors.
- **IL.** Where the runtime can make dynamic code (not under NativeAOT), blocks the native back
  end refuses are compiled to IL with one guest CPU; on hosts without a native back end every
  block goes to IL. The IL back end has no barriers and no atomic exclusive store, so with
  `--cpus` 2 or more only native code is made; a host without a native back end then interprets.
- **NativeAOT.** A NativeAOT binary makes no IL: blocks the native back end refuses stay with
  kwemu, `--jit` (Region, which compiles through WebAssembly to IL) is off, and on a host with no
  native back end `--jit=block` interprets.
- **`--hypervisor`** runs the guest's user code unchanged at EL0 of a virtual CPU of the host's
  hypervisor, arm64 hosts only: Hypervisor.framework on Apple silicon (the executable needs the
  `com.apple.security.hypervisor` entitlement) and KVM on Linux arm64 (the user needs `/dev/kvm`).
  Up to 15 CPUs, not with `--deterministic`, one such machine per process
  ([speed.md](speed.md#the-guests-code-in-a-virtual-machine)).
- **Windows.** Host directories have no Linux permissions (0777, or 0555 read-only) and
  case-insensitive names, and symbolic links in them need Developer Mode
  ([README](../README.md#host-systems)).

`cslinux info`, or `HostFeatures` in the library, says which of these the host it runs on has
([cli.md](cli.md#what-this-host-has)).

What the block JIT runs as machine code, and what it leaves to kwemu:

| Instructions | x64 host | arm64 host |
| --- | --- | --- |
| Integer, branches, loads and stores, LSE atomics (but CASP), exclusives, reads of CNTVCT_EL0 | machine code | machine code |
| Scalar floating point, AdvSIMD | machine code for the common forms; the rest called out to C# helpers on the same registers | the host's own instructions |
| AES, SHA-1, SHA-256, CRC32, PMULL | machine code (AES-NI and PCLMULQDQ where the host has them; the SHA rounds with SHA-NI) or helpers | the host's own instructions |
| SHA-512, RAX1 (SHA-3) | machine code | the host's own instructions with FEAT_SHA512 / FEAT_SHA3 |
| FPCR other than the default, CASP, system instructions, faults, system calls | kwemu | kwemu |

`CSLINUX_BBJIT_FALLBACKS=<file>` lists the instructions a workload left to kwemu.

## The guest

| | |
| --- | --- |
| Kernel | unkernel's Linux release kernel (the version is in [docs/comparison](comparison/README.md)), one CPU, or the SMP kernel with `--cpus 2`-`16`, which also has the options Android needs (Binder, DMA-BUF heaps, BPF system calls, IPv6, uinput and others) |
| Addresses | 48 bits; the top byte of a data address is ignored (TBI), and system calls take tagged pointers after `prctl(PR_SET_TAGGED_ADDR_CTRL)`; no MTE |
| Processor | AArch64. The guest sees `asimd asimddp aes sha1 sha2 sha512 crc32 atomics jscvt` (no SVE, no `rdm`) |
| Memory | up to 64 GiB (`-m`; the wasm64 kernel, LinuxWasm2Cs 0.20.0 on: 4 GiB before); no swap (`swapon` answers ENOSYS) |
| Images | OCI images for linux/arm64 (`--image`, `cslinux run`, `pull`, `load`), unkernel's Debian and Alpine (`--distro`); linux/amd64 images do not run |
| Devices | block devices, 9p host directories, the user-mode network, vsock; with `--display`: framebuffer, keyboard and pointer, sound, virtio-gpu (2D, 3D through the viewer's WebGL2), VA-API through the viewer's WebCodecs |
| Not in the kernel | KVM, virtio-balloon (free memory goes back with `--trim` instead), UDP-Lite |

## Programs that run

Run in Debian (`--distro debian`) with `--jit=block`. "CI" means a workflow runs it on every
schedule; the rest were run by hand and are dated.

| Workload | Result | How it is checked |
| --- | --- | --- |
| BusyBox shell, coreutils, pipes, ptys | ✅ | CI smoke test, every host |
| apt install from deb.debian.org | ✅ | CI (compat, x64 and arm64, `--cpus` 1 and 2) |
| CPython 3.13 test suite (45 modules; 35 thread/process/socket/asyncio modules with `--cpus 2`) | ✅ but `test_socket`'s UDP-Lite tests (no UDP-Lite in the kernel) | CI (compat) |
| zlib build and `make test`, Lua 5.5 build and its full test suite | ✅ | CI (compat) |
| Android 14 (redroid, an AOSP container image; `--as-init --cpus 4`) | 🟡 boots to its home screen; touch, typing, adb, APKs, network and WebView work; slow, no sound ([android.md](android.md)) | CI (compat: boot, an APK, an app); the rest by hand on Linux x64, Dec 22, 2026 |
| Node.js 20 (V8's JIT, which rewrites its code as it runs) | ✅ | CI (compat) |
| Rust: `cargo new`, `build --release` with crates.io dependencies, `run` | ✅ | CI (compat, timed) |
| .NET SDK 11: `dotnet new console`, three `build --no-incremental`, `run` (zip round trips) | ✅ | CI (compat, x64 and arm64, `--cpus 4`) |
| ASP.NET Core: `dotnet new web`, build, run, served through `-p` | ✅ | by hand (Dec 16), and in `scripts/bench/compare.sh --dotnet` |
| Building dotnet/runtime: `clr` and `libs` in full | ✅ on x64 (4 guest CPUs, about 4 h for `clr`); on arm64 too since the LSE atomics barrier fix (#213) | weekly (`runtime-build`, x64 and arm64) |
| dotnet/runtime library tests in the guest (System.Collections, Linq, Memory, Text.Json: 194,139 tests) | ✅ 0 failed on x64 and arm64, 4 guest CPUs (build and tests about 3 h on x64, 4 h on arm64) | weekly (`runtime-build`, x64 and arm64) |
| Go 1.24: `go test` of 13 standard packages | ✅ | by hand (Dec 16) |
| git 2.47: build and 14 `t/` scripts (1,936 tests) | ✅ | by hand (Dec 16) |
| OpenJDK 21 (HotSpot) | ✅ same output with 1 and 2 CPUs | by hand (Dec 16) |
| Rust crates' tests (`memchr` 112 tests), regex/serde_json/sha2 apps | ✅ | by hand (Dec 16) |
| FeatherQR (.NET, AdvSIMD and `Vector128` paths) | ✅ results equal the host's on x64 and arm64 | by hand (Dec 17-18) |
| X (Xorg fbdev, modesetting with glamor on virgl), xterm, twm, `glxgears` | ✅ | by hand (Dec 15) |
| Firefox ESR | ✅ browses; video decodes but drops most frames | by hand (Dec 15) |
| Chromium / Chrome for Testing under cage (Wayland), `--gpu --gl --va` | ✅ yahoo.co.jp, debian.org; 60 fps VP9 at 720p and 1080p from Wikimedia | by hand (Dec 16-17, M4 Mac mini) |
| YouTube in the guest's Chrome | ✅ signed in: plays to the end, up to 1080p / 720p60. Signed out, YouTube stops sending media after about 40 s to this client (a Linux arm64 Chrome; Rulidot's is cut the same way) | by hand (Dec 17) |

The compat runs are `.github/workflows/compat.yml` (`scripts/compat-test.sh`, `scripts/compat-dotnet.sh`) and the dotnet/runtime builds `.github/workflows/runtime-build.yml` (`scripts/runtime-build.sh`). Times beside
go-linux and Rulidot: [comparison/speed.md](comparison/speed.md).

## Known limits

- **Several CPUs on arm64 hosts.** The SMP kernel's plain loads and stores were not ordered on a
  weakly ordered host, so long multi-CPU workloads (dotnet/runtime's `libs`) could corrupt data or
  hang. LinuxWasm2Cs 0.16.0 orders them (wasm2cs `--ordered-memory`); x64 hosts never showed it.
  One CPU is not affected.
- **Speed.** The guest's processor is emulated: with `--jit=block` compute-bound code runs several
  times slower than on the host (about 7-10x on FeatherQR; [speed.md](speed.md#benchmarks)).
  Browsers are usable on light pages; a page's main thread is the limit.
- **Memory.** No swap: give a large parallel build enough memory (`-m`, up to 64 GiB) or fewer MSBuild nodes (`/m:3`).
- **Host network from the guest.** Nothing unless `--allow` names it; through a host that reaches
  the internet only by an HTTP proxy, `--proxy` carries TCP but not UDP.
- **Unix sockets** through `DialAsync` are untested (as in go-linux).
- **macOS x64** has no machine-code back end; **macOS virtual machines** (CI's runners included)
  cannot switch MAP_JIT memory, so the block JIT interprets there.

## The wasm2cs layer

The kernel reaches .NET as WebAssembly translated to C# by
[wasm2cs](https://github.com/guitarrapc/wasm2cs). unkernel's kernels need little of WebAssembly beyond
the MVP: bulk memory, and threads and atomics for the SMP kernel's shared memory. They use no
SIMD, exception handling, tail calls or GC. wasm2cs on its own supports the WebAssembly 2.0
spec, SIMD, multi-memory, memory64, threads, exception handling, tail calls, extended constant
expressions, typed function references and GC, each checked with the proposal's spec tests
([wasm2cs's feature table](https://github.com/guitarrapc/wasm2cs/blob/main/docs/comparison/wasm2go-wasm2cs-features.md#webassembly-features)).
GC support means the spec tests pass; output of GC languages (Kotlin/Wasm, Dart, J2Wasm,
wasm_of_ocaml, Hoot) has not been tried yet. None of this changes what runs in the guest, since
the kernel uses none of these features.
