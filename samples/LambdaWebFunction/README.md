# LambdaWebFunction

Apache httpd's official image (`httpd:2.4-alpine`) served from AWS Lambda
Web Functions: a Web Function runs one Node.js process that must listen on
`AWS_LAMBDA_HTTP_ENDPOINT`, on arm64, with no container runtime, no root and
no KVM. Here that process starts a NativeAOT binary that runs the image in a
cs-linux machine of its own process and publishes the guest's port 80 on the
endpoint, as `docker run -p` would.

```sh
cd samples/LambdaWebFunction
./package.sh               # out/function-linux-arm64.zip: upload it to the function's code bucket
./smoke-test.sh            # run it as a Web Function would, on this host's architecture
```

The function's runtime is `nodejs24.x`, whose entry file is the package's
`index.js`. Any other image works the same way: `./package.sh IMAGE PORT`.

## How it works

```
client ──HTTPS──▶ Lambda endpoint ──HTTP──▶ AWS_LAMBDA_HTTP_ENDPOINT (0.0.0.0:3000)
                                              │  Machine.Publish
                      node index.js ─spawn─▶ main (NativeAOT, this sample)
                                              │
                                            ┌─▼──────────────────────────┐
                                            │ machine: httpd:2.4-alpine  │
                                            │ httpd :80                  │
                                            └────────────────────────────┘
```

[package.sh](package.sh) builds the package, at most 512 MB unzipped:

| File | Size | What |
| --- | --- | --- |
| `main` | 45 MB (x64), 53 MB (arm64) | [Program.cs](Program.cs), NativeAOT, with the kernel |
| `image.img` | 75 MB | the image, converted once (`OciImage.WriteTo`; `OciImage.Read` opens it) |
| `image.snap` | 25 MB | the machine with httpd already taking connections (`Machine.SnapshotAsync`) |
| `index.js` | | starts `main` and passes SIGTERM on |

On a cold start `main` restores the snapshot (`Machine.Restore`) instead of
booting the kernel and starting httpd, so the guest is serving as soon as its
memory is read. `CSLINUX_LAMBDA_SNAPSHOT=0`, or `SNAPSHOT=0 ./package.sh`,
boots instead. httpd's output, which a Web Function sends to CloudWatch Logs,
comes from a file of the guest (`tail -F`), because a restored machine has
lost the streams of the host that started the server.

The binary is linked in .NET's cross-build image, against glibc 2.27: a
NativeAOT binary linked on a newer system does not start on Amazon Linux
2023's glibc 2.34 (Ubuntu 24.04 gives it `fmod@GLIBC_2.38`). The same image
links the arm64 binary on an x64 host. That image is x64 only, so on an
arm64 host the binary is linked in `amazonlinux:2023` itself, with its GCC.

The package is read-only in a Web Function, and `/tmp` (512 MB) is the only
place to write. The sample writes nothing: the machine's memory and the
image's writable layer are in the process's memory. `index.js` sets `HOME`
and `CSLINUX_CACHE` to `/tmp` for anything that needs a cache, as a Web
Function's environment has no `HOME`.

## What smoke-test.sh checks

It runs the package in an `amazonlinux:2023` container cut to a Web
Function's environment: the official Node.js 24 starts `index.js`, the
package is read-only in `/var/task`, `/tmp` is a 512 MB tmpfs, 2 GB of
memory, 2 CPUs, user 993, no capabilities, `no-new-privileges`. For both a
restored and a booted machine it measures three cold starts (from
`docker run` to the first 200), sends 64 requests 16 at a time, and stops the
container with 1 s of grace, as Lambda does after SIGTERM.

| Host (Dec 19 2026) | Cold start, restored | Cold start, booted | Memory, restored / booted |
| --- | --- | --- | --- |
| linux arm64, GitHub runner `ubuntu-24.04-arm` | 69-78 ms (44-48 ms in the process) | 234-278 ms (203-249 ms) | 165 / 198 MiB |
| linux x64, GitHub runner `ubuntu-26.04` | 172-189 ms (115-121 ms) | 523-572 ms (439-527 ms) | 191 / 243 MiB |
| linux x64, 4 cores (cloud VM) | 141-152 ms (86-95 ms) | 417-486 ms (379-418 ms) | 177 / 232 MiB |

The memory is the container's after the requests; a Web Function's
environment has 2 GB.

## What it does not show

- **Not run in AWS.** The test environment is a container; Lambda's own
  sandbox (a Firecracker microVM with its seccomp filter) may refuse
  something a container allows. The block JIT needs memory that is
  writable and then executable, as Node.js's own JIT does.
- **Isolation.** The guest runs as code of the Web Function's process, not
  in a VM of its own: a bug in cs-linux's emulator or block JIT that a guest
  program could exploit would give it the process, with the function's IAM
  credentials in its environment. Lambda's microVM still bounds the
  process. The guest has no outbound network (the default `NetworkConfig`
  allows nothing); requests come in only through the published port.
- **Speed.** The guest's code is translated (block JIT), not run natively:
  static files are fast, application servers (PHP, Java) are several times
  slower than on a native host.
