# Third-party software

What a program built with cs-linux carries that is not cs-linux's own,
under which license, and where its source is. The `cslinux` command
carries the same. cs-linux's own code is MIT licensed
([LICENSE](LICENSE)).

## The kernel

`LinuxWasm2Cs` 0.12.0, the NuGet package cs-linux references, is the Linux
kernel and initramfs that [unkernel](https://github.com/pithings/unkernel)
builds for WebAssembly, translated into C# by
[wasm2cs](https://github.com/guitarrapc/wasm2cs). It is licensed
GPL-2.0-only as a whole: the full text is
[licenses/unkernel/LICENSE](licenses/unkernel/LICENSE), and unkernel's
own notices for what it carries are
[licenses/unkernel/THIRD-PARTY.md](licenses/unkernel/THIRD-PARTY.md).

It holds two kernels, the uniprocessor one and the SMP one (`--cpus`), of
the same build, and the initramfs they share:

- **Linux** v7.3.8 with unkernel's patches and its `arch/wasm`, and
  unkernel's own code of the kernel, its emulator of the guest's CPU
  (kwemu) included (GPL-2.0).
- **BusyBox** 1.37.0, Alpine Linux's `busybox-static-1.37.0-r32` package,
  in the initramfs (GPL-2.0), linked statically with Alpine's **musl**.
- **unkernel's own programs** of the initramfs, its `kw` layer (`kwbox`,
  `kw-overlay`, `/usr/lib/kw/`, `libvulkan_kw.so`, `kw_drv_video.so` and
  their scripts), GPL-2.0-or-later; the initramfs carries their notice
  (`/usr/share/licenses/unkernel` of its layer). `kwbox` is built with
  Zig 0.16.0 and linked statically with its C library: **musl** 1.2.5
  and **Zig**'s own libc and compiler_rt, which stand in for part of
  musl.
- **musl** is MIT licensed
  ([licenses/musl/COPYRIGHT](licenses/musl/COPYRIGHT), musl 1.2.5's; the
  later releases' differ in a contributor's name), and so is **Zig**
  ([licenses/zig/LICENSE](licenses/zig/LICENSE), Zig 0.16.0's).

Its complete source, at the revisions built:

- unkernel's release
  [v0.3.0-261211-8c60aa6](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261211-8c60aa6)
  (commit
  [8c60aa6](https://github.com/pithings/unkernel/tree/8c60aa603a3e57e385b2abc7217702faf9a6cf81)),
  from whose source linuxwasm2cs's `.github/workflows/kernel.yml` builds
  the kernels translated (`vmlinux`, wasm64, UP and SMP; linuxwasm2cs's
  prerelease
  [kernel-0.3.0-261211-8c60aa6-wasm64-3](https://github.com/guitarrapc/linuxwasm2cs/releases/tag/kernel-0.3.0-261211-8c60aa6-wasm64-3):
  `unkernel-up-wasm64.wasm`, SHA-256
  `e2ad7714c558ce9d6f656ac8c345539dec4f84679de5941d7380da6a023954d3`, and
  `unkernel-smp-wasm64.wasm`, SHA-256
  `d30afe1e12fd402fc570fd53ab3afd705fca64ef600e6b5f2df4f41f70afc361`), with
  the initramfs and command line of the release's assets
  `unkernel-up.wasm` (SHA-256
  `00c447f7a6ff672b773d002b7e917982f436cf188a5a858f680d78798e084b69`) and
  `unkernel-smp.wasm` (SHA-256
  `39989e29104ca630eeeecc370f903150cbed52e8d14d886deb19db63293f3c49`). Its tree has the kernel's patches
  (`kernel/patches/linux`), unkernel's own code, and how the kernel and
  its initramfs are built (`kernel/build.sh`, `guest/base/pins.sh`).
- linuxwasm2cs's changes to that source, GPL-2.0 as what they change
  ([kernel/](https://github.com/guitarrapc/linuxwasm2cs/tree/v0.23.0/kernel)):
  `kernel/patches/linux` and `kernel/patches/kwemu` (both kernels) and
  `kernel/android.config` (the SMP kernel's options), applied by its
  `scripts/patch-unkernel.sh`.
- Linux at the stable commit
  [5c986616994475d0e5f56f22dfddd2fadcd2c07b](https://git.kernel.org/pub/scm/linux/kernel/git/stable/linux.git/commit/?id=5c986616994475d0e5f56f22dfddd2fadcd2c07b)
  (v7.3.8), from kernel.org, which unkernel's build patches.
- BusyBox 1.37.0: <https://busybox.net>, and Alpine's aports at
  [b52cea3a](https://gitlab.alpinelinux.org/alpine/aports/-/tree/b52cea3aa8201f39769a614bd1a3d422eafc8a1c/main/busybox),
  the package's build of `1.37.0-r32`.
- The translation: [linuxwasm2cs](https://github.com/guitarrapc/linuxwasm2cs)
  v0.23.0, which translates the assets with wasm2cs (replacing a few of
  the kernel's runtime helpers with C# bodies, `overrides/`) and
  publishes the package.

## The GL renderer of the display page

With `--gl` (`MachineConfig.Gl`), the display page loads unkernel's GL
renderer, `virgl.mjs` and `virgl.wasm` of the same unkernel release:
[virglrenderer](https://gitlab.freedesktop.org/virgl/virglrenderer)
(MIT) compiled to WebAssembly by Emscripten with unkernel's glue
(GPL-2.0-or-later); the module as a whole is GPL-2.0-or-later, and
unkernel's notices for its parts are in
[licenses/unkernel/THIRD-PARTY.md](licenses/unkernel/THIRD-PARTY.md).
cs-linux does not carry them: it downloads them from the release on first use, checks
their SHA-256 digests, and caches them. The page's stream handling
follows unkernel's `js/core/gl-stream.ts` (MIT).

## unkernel's page code

`src/CsLinux.Core/Viewer/Assets/unkernel.js` is unkernel's VA-API host
(`js/core/va.ts` and the codec modules it imports) and virtio-gpu 3D
renderer (`js/core/gl-gpu.ts` and the modules it imports) at the same
unkernel release, bundled for the page by `scripts/build-viewer-js.sh`.
`src/CsLinux.Core/Virtio/VirglBackend.cs` ports the device side of
`js/core/gl-gpu.ts`. They are MIT licensed, Copyright (C) 2026 Pooya
Parsa: [licenses/unkernel/LICENSE-MIT](licenses/unkernel/LICENSE-MIT).

## wland

With `--display=window` (`MachineConfig.Wayland`), the display page
runs [wland](https://github.com/pithings/wland)'s compositor, version
0.1.0-261208-e72f4c9 (npm package `wland`), the one whose relay
(`wlandr`) unkernel's Debian image of the pinned release carries.
`src/CsLinux.Core/Viewer/Assets/wland.wasm` is the compositor core as
published, unmodified, licensed under the Mozilla Public License 2.0;
its source is wland's repository at that version (`core/`).
`src/CsLinux.Core/Viewer/Assets/wland.js` bundles the package's client,
stream link and keymaps, MIT licensed. Both are Copyright (c) 2026
Pooya Parsa; the license text, both licenses, is
[licenses/wland/LICENSE](licenses/wland/LICENSE).
`scripts/build-wland-js.sh` fetches the package (checking its npm
integrity digest) and rebuilds both.

## go-linux

Parts of cs-linux are ports of [go-linux](https://github.com/goccy/go-linux):
the vsock, session, 9P, network and host-program code.
`src/CsLinux.Core/Resources/hostprog.linux-arm64` is go-linux's guest end
of host programs (`internal/hostprog/guest`) at commit
4ea7def10637184fe11efff1a32cf3323cd8a304 with
`scripts/hostprog/first.patch`, built by `scripts/hostprog/build.sh`.
go-linux is MIT licensed:

```
MIT License

Copyright (c) 2026 Masaaki Goshima

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## .NET

A program built with cs-linux runs on the .NET runtime and its base
class libraries, and a self-contained or NativeAOT build carries them:
they are MIT licensed ([licenses/dotnet/LICENSE.TXT](licenses/dotnet/LICENSE.TXT),
<https://github.com/dotnet/runtime>).
