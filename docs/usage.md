# Using cslinux

Common `cslinux` commands, each with a short clip of what it prints. The
[cslinux command](cli.md) page has every option; this page
shows what the commands look like when you run them.

The clips were recorded on an Apple M4 Mac mini (macOS, `cslinux` built
with NativeAOT, the default `--jit=block`). They run the commands as
shown, but pauses longer than 1.5 s are cut short, so they do not show
how long a command takes: see [Speed and the JITs](speed.md) for that.

- [Install](#install)
- [Run a command](#run-a-command)
- [Run an image, as `docker run` does](#run-an-image-as-docker-run-does)
- [Publish a port](#publish-a-port)
- [Share files with the host](#share-files-with-the-host)
- [Let the machine reach the network](#let-the-machine-reach-the-network)
- [Debian with apt](#debian-with-apt)
- [The .NET SDK](#the-net-sdk)
- [A display: a web browser in the guest](#a-display-a-web-browser-in-the-guest)
- [The docker command](#the-docker-command)

## Install

Download the archive for your system from the
[releases](https://github.com/guitarrapc/cs-linux/releases), or install
the .NET tool (one native binary, no .NET runtime needed to run it):

```sh
dotnet tool install -g CsLinux.Cli
cslinux version
```

## Run a command

`cslinux` alone opens an interactive shell (BusyBox); `exit` or Ctrl-D
powers the machine off. `-c` runs one command, prints its output, and
powers off, with the command's exit code as cslinux's.

```sh
cslinux -c 'uname -a'
cslinux -c 'nproc; free -m; df -h /'
```

![cslinux -c runs a command in a new Linux machine](images/usage/01-command.gif)

`-m <MiB>` sets the guest's memory (256 by default) and `--cpus <n>` its
CPUs (1 by default).

## Run an image, as `docker run` does

`cslinux run IMAGE [ARG...]` pulls a linux/arm64 image once, converts it,
caches it, and runs it. `cslinux images`, `cslinux pull`, `cslinux rmi`
and `cslinux save -o FILE IMAGE` work on that cache.

```sh
cslinux images
cslinux run alpine cat /etc/alpine-release
cslinux run alpine sh -c 'head -2 /etc/os-release; id'
```

![cslinux run starts an Alpine image](images/usage/02-run-image.gif)

`--image IMAGE` does the same for the other form: `cslinux --image alpine
-c '...'`.

## Publish a port

`-p HOST:GUEST` carries connections to a port of the host (127.0.0.1
unless you name another address) to a port of the guest. Ctrl-C stops
the image with its stop signal.

```sh
cslinux run -p 8080:80 nginx:alpine &
curl -sI localhost:8080 | head -2
curl -s localhost:8080 | grep '<h1>'
```

![nginx in the guest answers curl on the host through -p 8080:80](images/usage/03-publish.gif)

## Share files with the host

`-v HOST:GUEST` mounts a host directory in the guest (`:ro` for
read-only), and what the guest writes there is on the host. A name in
place of the host path is a [volume](volumes.md): a disk kept
in a file of the cache, which the next machine with the same name finds
again.

```sh
cslinux -v ./src:/work -w /work -c 'wc -l notes.txt; echo from-guest > out.txt'
cat src/out.txt
cslinux --image alpine -v demo-data:/data -c 'date > /data/first-boot'
cslinux --image alpine -v demo-data:/data -c 'cat /data/first-boot'
```

![A host directory and a named volume, seen from the guest](images/usage/04-volumes.gif)

What you change on the host reaches the guest's inotify, so a program in
the guest that watches its files, as development servers do to reload,
sees what you save in the editor of the host:

```sh
cslinux run -v ./src:/work -w /work -p 5000:5000 mcr.microsoft.com/dotnet/sdk:11.0 dotnet watch
```

The directories the guest has opened are watched, up to 32,768 per mount
on a Linux host. A file that was moved on the host shows as moved if
the guest knew it. A file that takes the place of another, as many
editors save, shows as a move from a name like `.host-1`. Nothing of
this runs in the guest before the first change on the host, and nothing is
repeated while no program there watches anything.

What the host writes to a file that a program in the guest has open for
writing is told too. Whose a change is follows from the file's size and
times before and after each write of the guest's. So a change of the
host's is not told if it comes during such a write (or within the few
milliseconds the host's clock for files counts in) and leaves the size as
that write does. Where the guest and the host append to one file at the
same time, one can go over what the other wrote: the guest learns of the
file's new end about a second later, or when it is told of the change.

`--put HOST:DIR` and `--get PATH:HOST` copy a file or a directory in
before the command and out after it, without a mount.

## Let the machine reach the network

A machine has no network until `--allow` names what it may reach: a host,
`*.suffix`, an address, a prefix, or `*` for everything. `--deny` blocks
a host whatever `--allow` says.

```sh
cslinux -c 'wget -qO- http://example.com/ | grep title'
cslinux --allow example.com:80 -c 'wget -qO- http://example.com/ | grep title'
```

![Without --allow the guest cannot resolve example.com; with it, it can](images/usage/05-network.gif)

## Debian with apt

`--distro debian` (or `alpine`) boots that distribution instead of the
BusyBox base, downloaded once and cached. Changes stay in memory unless
`--data FILE` gives them a disk: then what apt installed is there at the
next boot with the same file.

```sh
cslinux --distro debian -c 'cat /etc/debian_version'
cslinux --distro debian --data debian.img --allow '*' -c 'sudo apt-get update -qq && sudo apt-get install -qq -y cowsay'
cslinux --distro debian --data debian.img -c '/usr/games/cowsay Hello from Debian'
```

![apt installs cowsay on a data disk, and the next boot has it](images/usage/06-debian.gif)

## The .NET SDK

Any linux/arm64 image runs, the .NET SDK's too. Give it 2 GiB of memory
and a few CPUs, and mount the project's directory:

```sh
cslinux run -m 2048 --cpus 4 mcr.microsoft.com/dotnet/sdk:11.0 dotnet --version
mkdir app
cslinux run -m 2048 --cpus 4 -v ./app:/app -w /app mcr.microsoft.com/dotnet/sdk:11.0 \
  sh -c 'dotnet new console && dotnet run'
ls app
```

![dotnet new console and dotnet run in the SDK image](images/usage/07-dotnet.gif)

## A display: a web browser in the guest

`--display` gives the guest a screen, a keyboard and a mouse, shown on a
web page that cslinux serves (`http://127.0.0.1:6080/` by default): open
it in your browser. `--gpu --gl` lets the guest's GL draw with the
browser's GPU, and `--va` decodes its video there. Below, Debian runs a
browser in the `cage` kiosk compositor, shown in the Mac's Chrome
(`--cpus 4`; the guest's browser is Chrome for Testing for linux-arm64).

![A browser in the guest opens debian.org, on the display page](images/usage/08-browser.gif)

Install the programs once on a data disk, then boot with the display:

```sh
cslinux --distro debian --data gui.img --allow '*' \
  -c 'sudo apt-get update && sudo apt-get install -y --no-install-recommends cage chromium udev libva2 libva-drm2'
```

The command that starts the compositor and the browser, and what each
flag does, are in [The display, sound, GPU and video](display.md).
For a quick look without installing anything, Debian's image has a small
game:

```sh
cslinux --distro debian -m 1024 --display --sound -c glimmer
```

## The docker command

`cslinux dockerd` serves the Docker Engine API, so the `docker` command
(and docker compose, and libraries such as Testcontainers) runs its
containers as machines of that one process:

```sh
cslinux dockerd -H tcp://127.0.0.1:2375 &
export DOCKER_HOST=tcp://127.0.0.1:2375
docker run --rm alpine echo hello
docker run -d --name web -p 8080:80 nginx
```

A container's program runs under an init of the engine's, as with
`docker run --init`. `--init=false` makes the program process 1 itself,
which an image whose program is a system's init (systemd) needs.

What it serves is in the README's [With the docker command](../README.md#with-the-docker-command).
