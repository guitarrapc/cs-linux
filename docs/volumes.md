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
in it runs `chown`, as an image's entrypoint does.)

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
