# Third-party software

What a program built with cs-linux carries that is not cs-linux's own,
under which license, and where its source is. The `cslinux` command
carries the same. cs-linux's own code is MIT licensed
([LICENSE](LICENSE)).

## The kernel

`LinuxWasm2Cs`, the NuGet package cs-linux references, is the Linux
kernel and initramfs that [unkernel](https://github.com/pithings/unkernel)
builds for WebAssembly, translated into C# by
[wasm2cs](https://github.com/guitarrapc/wasm2cs). It is licensed
GPL-2.0-only as a whole, as the kernel it is translated from; the
initramfs carries unkernel's own license notices
(`/usr/share/licenses/unkernel` in the guest).

It holds Linux v7.3.8 with unkernel's patches, and the BusyBox system of
unkernel's initramfs.

Its complete source, at the revisions built:

- unkernel's release
  [v0.3.0-261207-8a09fc1](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261207-8a09fc1),
  whose asset `unkernel-up.wasm` is the kernel translated. Its tree has
  the kernel's patches, unkernel's own code, and how the kernel and its
  initramfs are built.
- The translation: [linuxwasm2cs](https://github.com/guitarrapc/linuxwasm2cs),
  which translates the asset with wasm2cs and publishes the package.

## The GL renderer of the display page

With `--gl` (`MachineConfig.Gl`), the display page loads unkernel's GL
renderer, `virgl.mjs` and `virgl.wasm` of the same unkernel release:
[virglrenderer](https://gitlab.freedesktop.org/virgl/virglrenderer)
(MIT) compiled to WebAssembly with unkernel's glue (MIT). cs-linux does
not carry them: it downloads them from the release on first use, checks
their SHA-256 digests, and caches them. The page's stream handling
follows unkernel's `js/core/gl-stream.ts` (MIT).

## unkernel's page code

`src/CsLinux.Core/Viewer/Assets/unkernel.js` is unkernel's VA-API host
(`js/core/va.ts` and the codec modules it imports) and virtio-gpu 3D
renderer (`js/core/gl-gpu.ts` and the modules it imports) at the same
unkernel release, bundled for the page by `scripts/build-viewer-js.sh`.
`src/CsLinux.Core/Virtio/VirglBackend.cs` ports the device side of
`js/core/gl-gpu.ts`. They are MIT licensed, Copyright (C) 2026 Pooya
Parsa.

## go-linux

Parts of cs-linux are ports of [go-linux](https://github.com/goccy/go-linux):
the vsock, session, 9P, network and host-program code.
`src/CsLinux.Core/Resources/hostprog.linux-arm64` is go-linux's guest end
of host programs (`internal/hostprog/guest.linux-arm64`), taken
unchanged at commit 5ae4ccdb24b1d1ff96269b256285de4a2c44ad03. go-linux is MIT licensed:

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
they are MIT licensed (<https://github.com/dotnet/runtime>).
