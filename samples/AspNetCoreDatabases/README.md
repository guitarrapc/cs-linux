# AspNetCoreDatabases

An ASP.NET Core app that keeps notes in PostgreSQL and caches them, and
counts visits, in Valkey, with both servers running in cs-linux machines of
the app's own process: no Docker, no services installed on the host. The
servers are the official `valkey/valkey:8-alpine` and `postgres:17-alpine` images,
pulled as `docker pull` would and run as `docker run -p` would.

```sh
cd samples/AspNetCoreDatabases
dotnet run -c Release
# open http://localhost:5000
```

```
info: Guests[0] valkey: booted valkey/valkey:8-alpine in 710 ms
info: Guests[0] postgres: booted postgres:17-alpine in 708 ms
info: Guests[0] valkey: 127.0.0.1:6379 of the guest is 127.0.0.1:33067 of the host, 4055 ms after start
info: Guests[0] postgres: 127.0.0.1:5432 of the guest is 127.0.0.1:39699 of the host, 4051 ms after start
```

The first start pulls both images into cs-linux's image cache.

## How it works

```
browser ──HTTP──▶ ASP.NET Core (this sample)
                    │ StackExchange.Redis (RESP)     Npgsql
                    ▼                                ▼
                  127.0.0.1:<free port>            127.0.0.1:<free port>     Machine.Publish
                    │                                │
                  ┌─▼────────────────────┐         ┌─▼──────────────────────┐
                  │ machine: valkey:8    │         │ machine: postgres:17   │
                  │ valkey-server :6379  │         │ postgres :5432         │
                  │ /data ── valkey.img  │         │ PGDATA ── postgres.img │
                  └──────────────────────┘         └────────────────────────┘
```

Valkey speaks RESP, so the app's client is StackExchange.Redis; it
reports the RESP version it is compatible with (7.2.4).

[GuestServer](GuestServer.cs) does for one image what
`docker run -d -p 127.0.0.1::PORT -v data:PATH IMAGE` does:

1. `OciImage.PullAsync` pulls the image (once; later starts find it in the
   cache) and `new Machine(new MachineConfig { Image = image, ... })` boots
   a machine on it.
2. A `Volume` (`MachineConfig.Volumes`), as `docker run -v`, gives the
   machine a disk of its own, `.data/<name>.img`: an ext4 file system,
   4 GiB but sparse, made on first use and mounted at the image's
   volume (`/data` for Valkey, `/var/lib/postgresql/data` for PostgreSQL)
   before the image's entrypoint (`Machine.EntrypointCommand`) starts,
   with the environment the image needs (`POSTGRES_PASSWORD`).
3. `Machine.WaitForAsync("tcp", "127.0.0.1:6379")` waits until the server
   listens in the guest, and `Machine.Publish` takes connections on a free
   port of the host's loopback and carries each to the guest's port.
4. When the app stops, the server gets the image's stop signal, as
   `docker stop` sends it (SIGTERM, and SIGINT for PostgreSQL): Valkey saves
   its dataset and PostgreSQL shuts down cleanly. Then `Machine.SyncAsync`
   flushes the volume and the machine stops.

So the notes and the visit count are there again at the next start. Delete
`.data` to start over.

## Servers of the cslinux command

The app uses a server of its connection string instead of starting one,
so the same servers can come from the `cslinux` command, as from
`docker run`, with named volumes (`-v NAME:PATH`) for their data:

```sh
cslinux --image valkey/valkey:8-alpine -v valkey-data:/data -p 6379:6379 &
cslinux --image postgres:17-alpine -m 512 -e POSTGRES_PASSWORD=pw \
  -v pgdata:/var/lib/postgresql/data -p 5432:5432 &
dotnet run -c Release -- \
  --ConnectionStrings:Cache=127.0.0.1:6379 \
  "--ConnectionStrings:Postgres=Host=127.0.0.1;Username=postgres;Password=pw"
```

Or from docker compose, with [compose.yml](compose.yml) and
`cslinux dockerd` in place of a docker daemon (compose names the volumes
after the project: `aspnetcoredatabases_pgdata`, `aspnetcoredatabases_valkey-data`):

```sh
cslinux dockerd -H tcp://127.0.0.1:2375 &
export DOCKER_HOST=tcp://127.0.0.1:2375
docker compose up -d
dotnet run -c Release -- \
  --ConnectionStrings:Cache=127.0.0.1:6379 \
  "--ConnectionStrings:Postgres=Host=127.0.0.1;Username=postgres;Password=pw"
docker compose down        # down -v removes the volumes too
```

## Endpoints

| Path | What it does |
| --- | --- |
| `GET /` | the page: `INCR visits` in Valkey, the latest notes, and where each server runs |
| `POST /notes` | inserts a note (form field `text`) into PostgreSQL and drops the cached list |
| `GET /api/notes` | the latest 20 notes, and whether they came from Valkey (cached for 30 s) or PostgreSQL |
| `GET /api/guests` | each server's image, host end point, start time and version |

## Configuration

`appsettings.json`, or `--Key=Value` on the command line:

| Key | Default | |
| --- | --- | --- |
| `Guests:DataDirectory` | `.data` | where the data disks are kept; empty keeps the data in the machines' memory |
| `Guests:Cache:Image`, `Guests:Postgres:Image` | `valkey/valkey:8-alpine`, `postgres:17-alpine` | the images |
| `Guests:Cache:MemoryMiB`, `Guests:Postgres:MemoryMiB` | 256, 512 | the machines' memory |
| `Guests:Postgres:Password` | `cs-linux` | the `postgres` user's password |
| `ConnectionStrings:Cache`, `ConnectionStrings:Postgres` | empty | a server to use instead of starting one |

## Start times

From the pull (cached) to the port taking connections, both machines
starting side by side, on a 4-core cloud x64 Linux VM with the block JIT:

| | Valkey | PostgreSQL |
| --- | --- | --- |
| machine booted | 0.7 s | 0.7 s |
| first start (initdb on a new disk) | 4 s | 9.6 to 13 s |
| later starts | 3.3 to 4 s | 4 to 6 s |

`smoke-test.sh` runs the app twice on a new data directory and checks
that the notes come from PostgreSQL and then from the cache, and that the
notes and the visit count outlive the restart.
