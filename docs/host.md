# How the host works

The host implements the kernel's imports, the same ABI that go-linux implements:

- A WASI subset: console, clock, random, the initrd file, and idle poll.
- Context switches: one .NET thread per kernel stack, with a semaphore handoff in
  `wasm_switch_to`.
- An IRQ word that the host ORs bits into.
- Block devices.
- Network: Ethernet frames to and from a user-mode TCP/IP stack (see [Networks](../README.md#networks)).
- vsock: the host end of virtio-vsock, which carries the session protocol for commands.
- Absent devices answer `ENODEV`.

Commands go to the session service of the base system (kwtty, AF_VSOCK port 1022) over a
host-side virtio-vsock implementation, as in go-linux. Host directories are served over
9P2000.L on vsock port 564, and host programs talk to the host over vsock port 1019.

How each part compares with go-linux is in
[comparison/go-linux-cs-linux-implementation.md](comparison/go-linux-cs-linux-implementation.md) (in Japanese).
