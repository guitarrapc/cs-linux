# Bundles: an image as one executable

`cslinux bundle` makes one executable file of cslinux itself and an OCI
image. Whoever gets the file runs the image's program like any other
program, with nothing to install, pull or unpack:

```sh
cslinux bundle nginx:alpine -p 8080:80 -o web                              # a server: ./web
cslinux bundle python:3-alpine --entrypoint python3 -v .:/work -w /work -o py
./py script.py a b                                                         # a command, in the current directory
```

- [Making one](#making-one)
- [Running one](#running-one)
- [Host directories, volumes and variables](#host-directories-volumes-and-variables)
- [Other systems](#other-systems)
- [Signatures](#signatures)
- [Giving one away](#giving-one-away)
- [The file](#the-file)

## Making one

```
cslinux bundle -o <file> [options] <image> [-- args...]
```

A bundle is a `cslinux run` that happens later: it takes the
[options](cli.md#options) of `cslinux run`, before or after the image, and
they become the defaults of every run of the file. The image is what
`cslinux run` takes: a reference (pulled now) or a path. `--` starts the
program's default arguments, in place of the image's Cmd.

| option | meaning |
| --- | --- |
| `-o, --output <file>` | the executable to write (on Windows, name it `.exe`) |
| `--name <name>` | the bundle's name, which its volumes are kept under (default: the file's name, without `.exe`) |
| `--no-template` | leave out the [boot template](speed.md#time-to-the-first-result), a saved boot of the bundle's machine: the file is smaller (by 25 MiB with the default memory), and its first run on a computer boots the machine and keeps a template in that user's cache |
| `--stub <cslinux>` | make it of another cslinux executable, such as [another system's](#other-systems) |

Options that name files only the maker has (`--disk`, `--data`,
`--initrd`, `--distro`, `--put`, `--get`, `--restore`) and `-c` are
refused. `-t` is not needed: the program has a terminal when the bundle's
input and output are one.

The bundle is made of the `cslinux` that makes it, which must be the
native executable (a release's, or the .NET tool's), not one run by
`dotnet`.

`cslinux bundle` prints the size, the host directories a run will ask to mount,
the image's ports that no `-p` publishes, and the image's volumes that no
`-v` keeps.

## Running one

Every argument is the program's, by docker's rule: the arguments replace
the image's Cmd and follow its Entrypoint. Standard input, output and
error and the exit code are the program's; an error of the bundle's own
exits with 125. Ctrl-C and SIGTERM stop the program as in `cslinux run`.
What the program writes outside a volume or a host directory is gone when
it exits.

Only when the **first** argument is `--cslinux`, options of cslinux
follow, up to `--`:

```sh
./web --cslinux -p 9090:80 -m 1024               # other options, the default command
./web --cslinux -p 9090:80 -- nginx -T           # and other arguments
./web --cslinux --info                           # the image, the options it was made with, the sizes
./web --cslinux --licenses                       # the licenses of what the file carries (the image's own aside)
./web --cslinux --verify                         # check the contents against their digests
./web --cslinux --help
```

An option given there goes over the bundle's: `-m`, `--cpus` and the like
replace it, `-p` replaces the one for the same guest port, `-v` the one for
the same guest path, `-e` the one of the same name; `--allow` and `--deny`
add to the bundle's.

A bundle starts from the template in it, so its first run is as fast as
the later ones. On a 4-core Linux x64 virtual machine, a bundle of a
small BusyBox image printed its line and was gone after 77 ms, the
same as `cslinux run` with a template in its cache; without a template
the first run took 288 ms. A run whose options change the machine
(`-m`) uses the user's cached templates instead, and one with volumes,
several CPUs, a display or `--hypervisor` boots, as with `cslinux run`.

## Host directories, volumes and variables

These are read where the bundle runs, not where it was made:

| option | in a bundle |
| --- | --- |
| `-v ./dir:/x`, `-v .:/x`, `-v ../dir:/x` | from the directory it is run in |
| `-v '~/dir:/x'` | from the home directory of who runs it (quoted, or the maker's shell puts in the maker's) |
| `-v /dir:/x` | that path |
| `-v name:/x` | a [volume](volumes.md) of the bundle's own: `volumes/bundles/<bundle's name>/name.img` in the cache directory, never the volume `name` of `cslinux run` or of another bundle. In a bundle a plain name is always a volume, also where a directory has that name |
| `-e NAME=value` | the value, which anyone can read in the file: not for secrets |
| `-e NAME` | the variable of who runs it, when it is set |

A host directory must exist when the bundle runs.

### Access to the computer it runs on

Whoever runs a bundle may not have made it, so a run asks before it uses
what the bundle's own options take of the computer: host directories and
files (`-v` of a path), host variables (`-e NAME`, when set), the network
(`--allow`), and ports open to other computers (`-p` with an address other
than 127.0.0.1).

```
py asks for access to this computer:
  host directory /home/me/project -> /work (read and write)
Allow? [y]es, [a]lways, [N]o:
```

"Always" is for this bundle and these accesses: in another directory,
`-v .:/work` is asked about again. The answers are files in
`bundles-allowed` in the cache directory; delete them to be asked again.
Without a terminal (a script, a service, a pipe) the bundle does not start
(exit code 125) unless the run allows it, with `--cslinux --allow-access`
as the first arguments or `CSLINUX_BUNDLE_ALLOW_ACCESS=1`. Options a run
gives itself after `--cslinux` are not asked about, nor are the bundle's
own volumes and ports on 127.0.0.1.

This shows what a bundle will do. It is no protection from a bundle whose
maker means harm: the file is a native program, so run only files you
trust.

The program has no network and no published port unless the bundle was
made with `--allow` and `-p`, or is run with them.

## Other systems

The image is linux/arm64 on every host, so only the executable in front
differs. `--stub` takes the `cslinux` of another system from that
system's [release archive](https://github.com/guitarrapc/cs-linux/releases):

```sh
cslinux bundle nginx:alpine -p 8080:80 --stub cslinux_v0.1.1_windows_amd64/cslinux.exe -o web.exe
cslinux bundle nginx:alpine -p 8080:80 --stub cslinux_v0.1.1_darwin_arm64/cslinux -o web-mac
```

The other system's executable must be of a version that has `cslinux
bundle`. A bundle made with `--stub` has no boot template (a template fits
only the build that made it); make the bundle on the system it is for to
have one.

Windows and macOS executables cannot be larger than 4 GiB, so neither can
bundles for them.

## Signatures

- **macOS.** Apple silicon runs only signed executables. The bundle is
  signed again, ad hoc, by cslinux itself, on any system, with the
  entitlements of the executable it is made of (the release's has the
  hypervisor's, for `--hypervisor`). To distribute it, sign it with a
  certificate: `codesign --force --sign "Developer ID Application: ..." --entitlements <file> web`.
  The payload is inside the `__LINKEDIT` segment, where `codesign`
  expects it.
- **Windows.** An Authenticode signature of the executable it is made of
  is left out, as it would not match. Sign the bundle with `signtool`
  after it is made; the bundle finds its contents in front of the
  signature.
- **Linux.** Nothing to sign. Don't `strip` or compress (`upx`) a bundle:
  both drop what follows the executable.

## Giving one away

The file carries the Linux kernel (GPL-2.0) next to cslinux (MIT), and the
image's programs under licenses of their own. Giving someone a bundle is
distributing all of them. `--cslinux --licenses` prints cslinux's notices
and license texts, with where the kernel's source is
([THIRD-PARTY.md](../THIRD-PARTY.md)); see to it that whoever gets the file
can get that source too, for as long as the GPL asks. What the image's
licenses ask is for you to look up, as when you push an image.

A bundle's image is as old as the bundle: nothing updates by itself.
Make the bundle again for the image's security fixes.

The boot template is the memory of a machine that has started and run
nothing yet: nothing of the maker's is in it. The random numbers of each
run are its own, as the kernel takes a new seed from the host when it
resumes.

## The file

```
the executable    cslinux for the target system
the image         converted (erofs, then its configuration), from a multiple of 64 KiB
the template      a boot template, from a multiple of 64 KiB (optional)
the manifest      JSON: name, image, options, arguments; each section's offset, length and SHA-256
the footer        64 bytes: "cslinux-bundle\n\0", the format, the executable's length, the manifest's place
(a signature)     Mach-O's or Authenticode's
```

Nothing is unpacked: the guest's disk reads are reads of the executable's
own file, and on Linux and macOS the template is mapped from it. `cslinux`
looks for the footer at every start, with one read at the end of its own
file. Offsets and lengths are checked before they are used, and the
readers are [fuzzed](fuzzing.md); the digests are checked by `--verify`
only, since hashing the image would take longer than starting it.
