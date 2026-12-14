# How the host works

The host implements the kernel's imports, the same ABI that go-linux implements:

- A WASI subset: console, clock, random, the initrd file, and idle poll.
- Context switches: one .NET thread per kernel stack, with a semaphore handoff in
  `wasm_switch_to`. Threads of ended tasks run new ones, and on Linux a switch wakes its
  target on the CPU it leaves.
- An IRQ word that the host ORs bits into.
- Block devices.
- Network: Ethernet frames to and from a user-mode TCP/IP stack (see [Networks](#networks)).
- vsock: the host end of virtio-vsock, which carries the session protocol for commands.
- Absent devices answer `ENODEV`.

Commands go to the session service of the base system (kwtty, AF_VSOCK port 1022) over a
host-side virtio-vsock implementation, as in go-linux. Host directories are served over
9P2000.L on vsock port 564, and host programs talk to the host over vsock port 1019.

How each part compares with go-linux is in
[comparison/go-linux-cs-linux-implementation.md](comparison/go-linux-cs-linux-implementation.md) (in Japanese).

## Networks

By default the guest has no network. With an allow rule
(`MachineConfig.Network.Allow`, CLI `--allow`) it gets eth0 on a virtual
subnet of its own: 10.0.2.15/24 by DHCP, gateway 10.0.2.2, DNS 10.0.2.3.
A user-mode TCP/IP stack on the host (a port of go-linux's
`internal/netstack`) terminates the guest's TCP connections and UDP
flows and makes each one on the host's sockets, if the rules allow it.

```csharp
var config = new MachineConfig();
config.Network.Allow.Add(new NetworkRule("*.nuget.org", 443));
config.Network.Deny.Add(new NetworkRule("10.0.0.0/8"));
```

Deny rules always win. Allow rules do not cover private or loopback
addresses unless `AllowPrivateIP` is set. A rule for a name permits the
addresses the host resolved when the guest asked, so a name cannot
resolve one way when it is judged and another way when it is used.
Nothing comes in from outside but answers: to serve from the guest, use
`Publish` (`-p`). `vm.DialAsync("tcp", "127.0.0.1:8080")` reaches a port
inside the guest with no network device at all (also `"unix"` and a
socket's path, or `"udp"`, where each write is one datagram).

On a `MachineNetwork`, a name resolves to an address of 198.18.0.0/15,
and a TCP connection to it arrives at the same port of the other
machine's loopback. The network carries nothing else, and what a machine
reaches outside is still what its rules say. `Disconnect`/`Connect` take
a machine off it for a while. A machine's host name is its name on the
network.

## Host directories

`MachineConfig.Mounts` (`new Mount(hostPath, guestPath, readOnly)`, CLI
`-v`) mounts host directories. The host serves each one over 9P2000.L
(a port of go-linux's `internal/p9` and `internal/hostfs`), and the
guest mounts it as root after boot, before the first program the host
starts. The guest sees every file as owned by uid 1000. Nothing in a
mount leads outside the host directory: paths are walked one name at a
time and a symbolic link on the way is refused, so a link is only ever
resolved by the guest, inside its own tree.

A distribution image (an erofs or ext4 file system labelled `kwroot`, as
unkernel publishes them) boots as the machine's root with
`MachineConfig.Image = DistroImage.Open(path)` (CLI `--distro`), under an
overlay kept in memory.

