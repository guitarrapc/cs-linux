# Third-party notices

cs-linux builds on, and carries, the following works.

## go-linux

Parts of cs-linux are ports of go-linux (<https://github.com/goccy/go-linux>): the vsock,
session, 9P, network and host-program code. `src/CsLinux.Core/Resources/hostprog.linux-arm64` is
go-linux's guest end of host programs (`internal/hostprog/guest.linux-arm64`), taken unchanged at
commit 5ae4ccdb24b1d1ff96269b256285de4a2c44ad03 (SHA-256
690f376bef542f3be633860929edf1605105d16095ff248418dba02da83d26e2).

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

## unkernel (through LinuxWasm2Cs)

The Linux kernel module (`unkernel-up.wasm`) and its base initramfs come from
<https://github.com/pithings/unkernel> releases, translated into C# by the package LinuxWasm2Cs
(<https://github.com/guitarrapc/linuxwasm2cs>, GPL-2.0-only as the kernel); the initramfs carries
its own license notices (`/usr/share/licenses/unkernel` in the guest).
