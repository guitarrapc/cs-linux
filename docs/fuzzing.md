# Fuzzing what the host reads

Everything cslinux reads from outside the host process can be anything:
an image file someone sent, a snapshot file on disk, and every byte the
guest's kernel hands the host's devices (a guest's root user, or a bug in
its kernel, controls those). Two fuzzers feed such input in on purpose.
Any input may fail; none may crash the host, hang it, make it allocate
without bound, or let the guest reach outside what it was given. The
block JIT's own fuzzer, which checks translations against kwemu, is in
[speed.md](speed.md#checking-translations-against-kwemu).

## The host's readers (`tests/CsLinux.Fuzz`)

A mutation fuzzer (AFL-style byte, integer and splice mutations, plus
numbers in text: JSON headers, tar's octal fields) over seeds of each
format, run in process:

| Target | What it reads |
| --- | --- |
| `snapshot` | `MachineSnapshot.Read`: a snapshot file (`--restore`) |
| `restore` | a snapshot that passes its checks, with any header and memory, restored and run (slow: a machine a run) |
| `converted` | `OciImage.Read`: a converted image (erofs and its configuration) |
| `bundle` | a [bundle](bundles.md)'s footer, manifest, image and boot template, and the headers of the executable a bundle is made of (Mach-O, PE) |
| `layer` | a layer's tar, tar.gz or tar.zst, laid over a root file system and written as erofs |
| `archive` | `OciImage.Load`: an OCI layout or Docker archive tar; blobs can be renamed to their content's digest, so that changed documents get past the digest checks |
| `vsock` | packets from the guest's AF_VSOCK driver, with the host's side reading and writing |
| `p9` | 9P2000.L requests to a host directory share; a directory beside the share, which the share's links point to, must not change |
| `virtqueue` | rings and descriptors in guest memory that the host follows with raw pointers (VirtioHost, the balloon) |
| `wire` | what a guest process sends a host program's session (vsock port 1019) |
| `engine` | what an engine process ([sandbox.md](sandbox.md)) sends the process that has its machine's devices: packets, frames, snapshots, disk requests (Linux) |

A run fails on an exception that is no clean error (a clean error is an
`IOException` or `InvalidDataException` that says what is wrong with the
input; a `NullReferenceException`, an index out of range or a JSON
exception that leaks out is a bug), on an input that does not end within
the target's limit, and on one that makes the reader allocate beyond its
bound (a few times the input, for the formats that hold data).

```
dotnet run -c Release --project tests/CsLinux.Fuzz -- list
dotnet run -c Release --project tests/CsLinux.Fuzz -- run snapshot --seconds 60 --seed 1
dotnet run -c Release --project tests/CsLinux.Fuzz -- run all --seconds 300
dotnet run -c Release --project tests/CsLinux.Fuzz -- replay snapshot fuzz-out/snapshot-crash-....bin
```

A failure writes the input to `fuzz-out/` and prints it as base64 when it
is small, with the `replay` command. The same seed makes the same inputs.

## Syscalls in the guest (`tests/CsLinux.Tests/Guest/sysfuzz.c`)

A static guest program, without libc, that makes random syscalls with
random arguments, syzkaller-style without coverage: about 60 calls on
files of a host directory share, sockets (vsock to the host's own ports:
9P, host programs, forwards; TCP and UDP through the network device;
Unix), pipes, epoll, eventfd, memfd and devices (`/dev/fb0`,
`/dev/dri/card0`). Pointers are into a buffer, NULL, unmapped, kernel
addresses or the buffer's end; sizes and flags come from edge values.
Children make calls at the same time, and a timer ends blocking calls.
`scripts/sys-fuzz.sh` runs seeds and checks the host: no .NET exception
or signal, an end within the time limit, the fuzzer's own end line, and
nothing changed outside the share.

```
scripts/sys-fuzz.sh <cslinux> [first seed] [seeds] [calls] [cslinux options...]
scripts/sys-fuzz.sh out/cslinux 1 8 20000 --cpus 2 --allow 192.0.2.1
```

A failing seed prints its command; `-v` after the guest's arguments
prints each call and its result, so the last call before a hang is named.

## In CI

Every change: 80 seconds over the host's readers with a fixed seed, and
three syscall seeds (ci.yml). Every day, on x64 and arm64, new seeds:
three minutes a reader and eight for `restore`, and 45 syscall seeds of
50,000 calls on one CPU, on two CPUs with a network device, and with a
display and a GPU (compat.yml).

## What they found

- A snapshot file whose header was not valid JSON ended `--restore` with
  an unhandled `JsonException` (a stack trace instead of a message), and
  so did a converted image's configuration.
- A snapshot file of a few kilobytes could make `MachineSnapshot.Read`
  allocate up to 2 GB: a run's size was taken from the file and
  allocated before its data was read. Runs are now checked against the
  memory and the header before anything is read, and their data is
  allocated as it arrives.
- A layer whose tar said a V7 entry was a device ended the image's
  conversion with an `InvalidCastException`: V7 has no device numbers,
  and the entry is now a device 0, 0, as Go's archive/tar reads it.
- A snapshot whose memory made the kernel trap ended `--restore` with
  "the machine has stopped"; it now says why ("the kernel failed: out of
  bounds memory access"). The trap itself is the sandbox holding: the
  kernel's memory accesses are checked, so memory that is no kernel's
  ends the machine, not the host.

- On an arm64 host, a virtqueue whose rings the driver put at addresses
  that are not aligned made the host's acquire read of the ring's index
  fault (an alignment fault, reported as a `NullReferenceException`):
  rings must now be aligned as virtio requires (descriptors 16, available
  2, used 4), else the queue is refused. An available index more than a
  queue's size ahead now makes the device need a reset instead of taking
  up to 65,535 chains. The same review found the first tier running a
  guest's LDAR or STLR at an address that is not aligned as the host's
  acquire or release access, which faults on arm64 too: those go to kwemu
  now, as the native code's do.

The syscall fuzzer has found nothing in the host yet. What it shows, by
design and as in go-linux: a guest's root user can set any mode bits on
files of a writable share, setuid and setgid included, and fill the
host's disk through it. Mount a share read-only (`-v host:guest:ro`) for
guests you do not trust.
