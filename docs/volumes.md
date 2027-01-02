# Volumes

A `Volume` is what `docker run -v NAME:PATH` gives: a disk of the
machine's own, kept in a file of the host, whose ext4 file system the
machine has mounted at the path of its root (of the image's root, with an
image) before any of its programs start. As docker's, a volume that is
empty when it is mounted takes what the image has at that path (its
files, owner and mode; not with `NoCopy`). Unlike a
host directory, its owners and modes are the guest's and stay with it, so
a server that must own its data directory, as PostgreSQL must, can keep it
there. (On a host directory the owners are the machine's to remember: they
last as long as it runs, and the next one sees uid 1000 until something
in it runs `chown`, as an image's entrypoint does.
[More](#owners-on-a-host-directory).)

```csharp
var config = new MachineConfig { Image = postgres, MemoryBytes = 512UL << 20 };
config.Volumes.Add(Volume.Named("pgdata", "/var/lib/postgresql/data"));
using var db = new Machine(config);
_ = db.RunAsync();
var entrypoint = db.EntrypointCommand();
await using var server = await db.StartProcessAsync(
    new GuestCommand(entrypoint.Args[0], entrypoint.Args.Skip(1)) { Env = ["POSTGRES_PASSWORD=pw"] });
// ...
server.Signal(postgres.Config.StopSignalName);   // as docker stop: PostgreSQL's is SIGINT
await server.Exited;
await db.SyncAsync();                            // what the guest wrote is in the file
```

`Volume.Named` keeps the file in `Volume.Directory` (`volumes` in
CSLINUX_CACHE, or in the user's cache directory); `new Volume(path,
guestPath)` keeps it where it says. The file is made on first use from
the kernel's data disk template: 4 GiB, sparse, so it takes only what the
guest writes. One machine at a time uses a volume. `cslinux` stops its
command with the image's stop signal on Ctrl-C or SIGTERM and syncs
before the machine stops.

## With docker compose

Volumes and host directories are mounted from the outside in, whatever
order they are written in: with `-v deps:/app/node_modules -v .:/app`
the volume is at `/app/node_modules`, over the host directory's. As
docker's, an empty volume there takes what the image has at the path, not
what the host directory has, and a mount point the outer directory does
not have is made in it, on the host (a read-only one must have it).

`cslinux dockerd` serves volumes too (`docker volume`, `-v NAME:PATH`,
`--mount type=volume`, and compose's `volumes:`), kept where
`cslinux -v NAME:PATH` keeps them (`EngineOptions.VolumeDirectory`). A
volume is the disk of one machine at a time: two running containers
cannot share one.

```yaml
# docker compose up -d, down, and up again: the data is still there; down -v removes it.
services:
  db:
    image: postgres:17-alpine
    environment: { POSTGRES_PASSWORD: pw }
    volumes: [ "pgdata:/var/lib/postgresql/data" ]
    ports: [ "5432:5432" ]
volumes:
  pgdata:
```

[Back to the README](../README.md)

## Owners on a host directory

A host directory (`-v /host/dir:/guest/dir`, `Mount`) shows its files as
owned by uid and gid 1000. A file the guest makes shows the user who made
it, and a `chown` is kept, in the machine's memory: the host's owners
never change, and a machine that starts later, or is restored from a
snapshot, sees uid 1000 again.

- An owner follows its file through renames and hard links, and stays
  while the file has a name or is open.
- A machine remembers up to 1,048,576 files, over all its host
  directories (about 64 bytes each). Files of uid and gid 1000 are not
  counted, and a removed file makes room, unless the host removes it from
  a directory the guest never looked at: the machine is not told of that.
- A hard link is the file's other name while a program has the file open
  by a name that is removed or replaced: the other one opens the file, and
  never what has the old name now. Of the links a guest makes, 16,384
  names are remembered (those of open files first); opening one beyond
  that can fail with `ESTALE` in that case.
  Where the host tells no file from another (neither an id nor an inode
  number, as on some Windows volumes), such an open always fails with
  `ESTALE`, also for a hard link made while the file is open: what has a
  name cannot be known to be the file. Opening a name the guest looked up
  itself works as ever.
- This holds as well while several mounts show the same files and work on
  them at once. What the host does to a file at the same moment is not
  held back.
- With no room left, a `chown` of one more file fails with `ENOSPC` and
  changes nothing. So does making a file, directory or symbolic link,
  unless both its uid and its gid are 1000 (so for root, and for uid 1000
  in a directory whose setgid bit gives another group). It would show uid
  and gid 1000: another user could not even `chmod` what it made, and for
  uid 1000 the group would be lost. Files that are there can still be
  opened, written, removed and given to uid and gid 1000, which makes room.
- Where the host's file system keeps no creation times (some network
  ones), the machine cannot tell a file from a later one of the same
  inode number: every file shows uid 1000, and `chown` has no effect.
- On Windows and macOS, on a file system other than NTFS, ReFS and APFS, a
  program that changes a file's creation time makes it another file here:
  it shows uid 1000 again. On those three a file is known by its number
  alone, which they are not known to give out again, though Windows does
  not promise it: if one did, a new file would show a removed one's owner.
