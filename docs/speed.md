# Speed and the JITs

The README's [Speed](../README.md#speed) in full: the interpreter, the two JITs, how the block JIT is kept safe and checked, and the benchmarks.

## The interpreter

The guest's processor is emulated. Measured inside the guest, without
the guest JIT:

| | shell loop, 20,000 iterations | `dd 8M \| sha256sum` |
| --- | --- | --- |
| cslinux, published (ReadyToRun) | 2.2 s | 1.0 s |
| cslinux, NativeAOT | 2.3 s | 1.0 s |
| cslinux, `dotnet run` (JIT) | 3.5 s | 1.8 s |
| go-linux (wasm2go, same kernel) | 2.5 s | 1.3 s |

Use `dotnet publish` (NativeAOT, or ReadyToRun) rather than `dotnet run`: the
emulator's dispatch functions are very large, and the .NET JIT compiles
methods over its size limits without optimization.

The LinuxWasm2Cs package raises the code generator's `JitMaxLocalsToTrack`
for NativeAOT and ReadyToRun: by default it stops inlining into a method of
about 920 locals, and the SMP kernel's interpreter loop is one. Without it the
interpreter with `--cpus 2` ran 2-4x slower than with one CPU (x64, loop
100,000: 20.2 s instead of 11.0 s on the wasm32 kernel, 36.1 s on the wasm64
one; with it 10.9 s). Under `dotnet run` set
`DOTNET_JitMaxLocalsToTrack=16384` for the same.

### Guest code in host processes (opt-in, arm64 Linux)

`cslinux --direct`, or `MachineConfig.DirectExecution` in the library, asks
for it; `CSLINUX_DIRECT=1` asks for every machine of a process, and
`--direct=none` (`DirectExecution = false`) is above that. It needs an arm64
Linux host with Linux 6.12 or later and 4 KiB pages (`cslinux info` says), and
does not go with `--hypervisor` or `--deterministic`: a machine that asked and
runs without says why on stderr, and `Machine.RunsDirectly` tells which. The
machine that boots for a boot template never runs so.

Direct execution runs the guest's user code on the
host's own CPU, unchanged and without `/dev/kvm`: the code is neither
interpreted nor translated. Each address space of the guest gets a host process
that has the guest's pages mapped and little else (`Jit/Direct/stub.c`).
seccomp turns its system calls into signals, and its page faults are signals
too; `DirectCpu.cs` takes the registers from the signal's frame and gives the
event to the guest's kernel, which is the same translated kernel as always. It
takes over kw_run and the TLB flushes, as the block JIT does; kwemu runs what
the host's CPU cannot run in such a process.

What takes long in the guest's own code gains the most, and starting many small
processes the least. A GitHub arm64 runner (Neoverse N2), December 2026, with
everything in processes (see below), medians of three runs (Docker: two); the
shell loop has 1,000,000 rounds, the processes are `/bin/true`:

| | block JIT | direct | Docker |
|---|---|---|---|
| `dotnet new console`, `build`, run | 48.8 s | 9.7 s | 3.9 s |
| `sha256sum` of 256 MiB | 8.2 s | 4.7 s | 1.1 s |
| shell loop | 9.1 s | 1.6 s | 1.4 s |
| 500 processes | 0.31 s | 0.79 s | 0.23 s |

With `--cpus` each guest CPU has processes of its own for the address spaces it
runs, all with the same memory. Each side of a hand-over between cslinux and
such a process spins a little for the other before it sleeps, unless as many
guest CPUs are at work as the host has cores. Another runner (Neoverse V3, four
cores), means of two or three runs, also
with everything in processes; the lower rows are four such commands at a time:

| | block JIT, 1 CPU | 4 CPUs | direct, 1 CPU | 4 CPUs | Docker |
|---|---|---|---|---|---|
| `dotnet new console`, `build`, run | 27.1 s | 27.2 s | 5.0 s | 5.6 s | 2.2 s |
| 4 x `head`, `sha256sum` (64 MiB) | 4.6 s | 1.7 s | 3.5 s | 2.5 s | 0.5 s |
| 4 x `gzip`, `gunzip` (32 MiB) | 15.6 s | 4.3 s | 7.8 s | 5.1 s | 1.4 s |
| 4 x 500 processes | 0.50 s | 0.35 s | 2.1 s | 2.0 s | 0.16 s |

With the block JIT on, a new address space runs on the JIT first
and goes to a process once its time there is used up. It starts with
2 ms, and each event that ends a run adds what the hand-over would have cost a
process (4 us for a system call, 40 us for a page fault), up to 10 ms. So small
programs end on the JIT, and a shell that mostly starts others stays there, as
each fork makes it fault on its pages again. While as many guest CPUs are at
work as the host has cores, each event adds 80 us, as both sides of a hand-over
then sleep and are woken: pipelines that fill the machine stay on the JIT. One
that is in a process by then goes back when its hand-overs have cost it 10 ms
more than the JIT would have. With one CPU, on the V3:

| | block JIT | all in processes after 2 ms | as above |
|---|---|---|---|
| 1,000 processes | 0.24 s | 0.64 s | 0.26 s |
| 4 x 500 processes | 0.50 s | 1.06 s | 0.53 s |
| `head`, `cat`, `wc` (128 MiB) | 3.3 s | 2.2 s | 2.2 s |

With several CPUs, a CPU's JIT is not told of code that another CPU's process
changes, so the two are kept apart by page (`Jit/Direct/CodePages.cs`). The JIT
translates no page that some process has mapped for writing: a program with code
there goes on in a process. Before a process gets a translated page for
writing, every CPU's JIT is told to drop it. An IC IVAU always runs in a
process, where it reaches every core, and the JITs then compare what they
translated with memory. On N2 runners with four cores and `--cpus 4`, medians
of 12 to 24 runs (the pipelines four at a time: means of 12):

| | block JIT | all in processes | as above |
|---|---|---|---|
| 1,000 processes | 1.2 s | 2.7 s | 1.3 s |
| 4 x 500 processes | 0.77 s | 3.3 s | 0.77 s |
| `head`, `cat`, `wc` (128 MiB) | 2.6 s | 2.2 s | 1.6 s |
| 4 x `head`, `sha256sum` (64 MiB) | 2.5 s | 7.4 s | 2.5 s |
| 4 x `gzip`, `gunzip` (32 MiB) | 6.0 s | 7.8 s | 3.8 s |
| `dotnet new console`, `build`, run | 48 s | 11.9 s | 11.5 s |

Work that is only computing gains fully from the CPUs (four shell loops at a
time, on the N2: 6.6 s with one, 1.8 s with four). Work that is mostly system
calls gains less, as a hand-over takes two cores to be fast: with all four busy
the block JIT is ahead there, and such programs stay on it. A small `dotnet build` does one thing at a time,
in Docker too, and is a little slower with more CPUs.

Limits:

- arm64 Linux 6.12 or later (reads of the counter must trap) with 4 KiB pages,
  and seccomp. Elsewhere the machine says so and runs as without it.
- Not `--deterministic`: time is the host's, not a count of instructions.
- The guest's memory is a file in memory of its own, so machines restored from
  one snapshot do not share its pages.
- The instructions are the host CPU's. The guest's kernel tells programs of the
  features the emulators have (HWCAP), fewer than most CPUs: one instruction in
  70 of a random sample runs on a Neoverse N2 or V3 and is undefined to the
  emulators (half-precision arithmetic, SQRDMLAH, complex-number, SM3 and SM4,
  matrix-multiply and BFloat16 instructions, FlagM, memory tags, PACGA). A
  program that tries an instruction rather than asking finds it to work, so an
  address space that meets such an instruction on the JIT goes on in a process
  for good: what is undefined is the CPU's to say, wherever the program is
  running. Everything both have gives the same results: `fuzz <seed> <cases> -r`
  (`tests/CsLinux.Tests/Guest/fuzz.c`) prints a line for each one-instruction
  case, the same cases wherever it runs, and 240,000 of them run on the CPUs
  themselves, on kwemu, on the decoded-form interpreter and on the block JIT
  differ in nothing else. Not kept apart for the guest's threads: SVE's
  registers beyond the 128 bits of V0 to V31, which the guest is not told of.

Such a process has two files open (the guest's memory and a small one of counters),
can make six system calls, each at one instruction and with checked
arguments, and has none of cslinux's memory. The guest's code can jump into the
code around those calls: `tests/CsLinux.Tests/Guest/directattack.c` does so at
every one of them, and `DirectCpuTests` checks that nothing comes of it.

### The decoded-form interpreter

`cslinux --jit=none` on one CPU (not `--deterministic`) runs the guest's code
on cslinux's own interpreter instead of kwemu's (`CSLINUX_INTERP=kwemu` for
kwemu's; the library takes it with `CSLINUX_INTERP=decoded`, its default being
kwemu's): the
block JIT's first-tier forms (16 bytes an instruction, decoded the first time
it runs) in pages of 1,024, run by one loop that goes from form to form and
page to page without going back to the kernel's `kw_run`, each form ending in
a jump of its own by the next form's kind (`BlockCpu.Loop.cs`; the loop is
made by `scripts/gen-interp-loop.py`, `CSLINUX_INTERP_THREADED=0` runs the
plain switch to compare). No code is made, so it runs where the block JIT
cannot. It takes over kw_run, kw_set_pgd and the TLB flushes, as the block JIT
does; the kernel is unchanged, and kwemu runs every instruction it has no form
for (FP and SIMD arithmetic, system instructions, faults). A form is not compared with its word again: stores into a page with
forms (the page has no write entry in the TLB) unmake the forms they write
over, an IC IVAU those of its page, and after a TLB flush a page's forms are
compared with its words before they run again (the slot keeps the words its
forms were made from, so an unchanged page is one comparison of 4 KiB). A page
may be in either of two slots its number hashes to, so that two pages in use
that hash alike both keep their forms.

What each instruction costs in the loop is kept small: instructions are
counted at the branches that end a run of them, not one by one (the loop may
run past its budget by a page's worth, which is spent, as the block JIT's
native code may); the zero register is a word of the state that reads as zero
and another that takes what is written to it, so no form tests for it; an
access's TLB entry is tagged with the page of its last byte, so a hit is also
in one page, and a miss looks in the TLB's second way before it calls out; a
compare or test (`SUBS`, `ANDS` of an immediate, and `ADDS`, as in a JavaScript engine's overflow
check `ADDS` + `B.VS`) runs the `B.cond` after it in
the same step, from the flags it just made; a form whose next one is nearly
always of one kind (a load pair after a load pair, `BR` after the epilogue's
`LDP`, `B.cond` after `CCMP`) tests for that kind and jumps straight to it; each form's own jump to the next
has a table of the most frequent forms alone (the forms are numbered by how often
they run, so that table is small enough to stay in the cache), the rest going by
the loop's full one; a
branch to another page goes to the form it went to last time while no TLB flush
or new page in a slot came since (else it looks the page up in a small table of
the pages it went to before); and instructions the shared first tier has no form for but which
are frequent in compiled code (`FMOV` between general and FP registers,
`MRS FPCR`, `MRS TPIDR_EL0`, `BFI`/`BFXIL`, `REV`, `CLZ`, `RBIT`, `DUP`, `MOVI`, `LDAR`/`STLR`,
`LDXR`/`STXR` as the generic step runs them, `LDR` (literal), and SIMD `LDR`/`LDP` of Q or D
registers) have forms of
the loop's own instead of a step through the generic decoder.
Register operands are specialized by their shift too: `AND`, `ORR` and `EOR` of
a register shifted by `LSL`, `LSR`, `ASR` or `ROR`, `ADD` and `SUB` of one
shifted left, and `ROR` of an immediate each have a form of their own with the
amount alone, rather than a form that picks the shift's type every time it runs
(hash functions' `EOR` of a rotated register: `sha256sum` 18% faster). So are
loads and stores at a register's offset: one form for each size and for each
extension of the offset (`LSL`, `UXTW`, `SXTW`), with the shift alone (`gzip`
9% faster).

Cloud x64 (Xeon 2.3 GHz), NativeAOT, alpine:3.22 (node:22-alpine for node),
whole command, best of three (node: of two) (Dec 21):

| | kwemu (`--jit=none`) | decoded forms | go-linux |
| --- | --- | --- | --- |
| shell loop, 100,000 iterations | 11.6 s | 7.8 s | 14.1 s |
| `dd 32M \| sha256sum` | 4.5 s | 2.3 s | 5.9 s |
| `seq 1000000 \| gzip \| gunzip` | 17.6 s | 8.6 s | 23.4 s |
| node: 300k objects to JSON and back | 11.5 s | 7.8 s | 13.6 s |

Large programs that run most of their code only a few times gain little:
`dotnet new console` in the .NET SDK image takes about as long with either
interpreter (95 s and 93 s), since most of its time goes to making forms.

The NativeAOT binary is compiled with a profile of the CLI running shell
commands (static PGO; `src/CsLinux.Cli/pgo`, made by `scripts/pgo.sh`):
process creation is 15-17% faster with it, `find` 4-7%. `-p:CslinuxPgo=false`
publishes without it.

## Time to the first result

A machine's boot is short (the kernel reaches `/init` in about 12 ms
under NativeAOT); most of the time to its first command's output is the
base system starting (BusyBox init and its scripts, a few dozen
processes) on the interpreter. So a machine starts from a **boot
template** (`MachineConfig.BootTemplate`, on by default; `false` or
`CSLINUX_TEMPLATE=0` turns it off): the first machine of a kind boots,
is saved once its base system is up, before its mounts and host programs
go in, and is written to `templates` in the cache directory
(`MachineConfig.BootTemplateDirectory`; about 17 MB a kind, the 8 used
last kept). Every later machine of that kind, in this process or the
next, resumes it as `Machine.Restore` does and then puts its own mounts,
programs and network rules in place. A kind is the kernel and cs-linux
builds, the number of CPUs, the memory size, command line, initramfs,
image and whether there is a network; a machine with disks or volumes,
a display or other devices, a console stream or `Deterministic` boots
each time. `Machine.StartedFromTemplate` says which happened. A machine
from a template has the template's kernel log and
`/proc/sys/kernel/random/boot_id`; its random numbers are its own.

The first run of an image makes a template too. `cslinux` boots it while the
image is downloaded and converted, and so does a program that names the
machine's config in `OciOptions.BootAhead`:

```csharp
var config = new MachineConfig();
config.Image = await OciImage.PullAsync("python:3.13-slim", new OciOptions { BootAhead = config });
using var machine = new Machine(config);
```

If the image cannot be prepared, your program's machine is never started. The machine that was
booted ahead for the template may be running by then; it is ended, and no template is kept. For
this the guest sees an OCI image on a disk of at least 64 GiB (`/dev/wda`): 64 GiB with zeros
after the image's file system, or the image's own size if that is larger; the machine booted
ahead is not used then.

On Linux and macOS a machine maps the template's file copy-on-write instead of reading it: the
file keeps the memory in chunks of whole 64 KiB pages, each mapped privately at its guest
address, so the guest reads a page from the file (the page cache, shared by every machine of the
kind) when it first touches it and copies it only when it writes it. Resuming takes well under a
millisecond whatever the template's size. A page the guest gives back to the host then reads the
template's content again, not zeros; only free pages are given back. Windows reads the chunks in.

A program's first result (`new Machine()`, `RunAsync`, the first `ExecAsync`, measured from
`Main`; x64 cloud container, 4 cores, 2026-12-19,
[comparison](comparison/speed.md#time-to-the-first-result-embedded)):

| | boots | from a template |
| --- | ---: | ---: |
| NativeAOT | 83 ms | 13 ms |
| JIT host (`dotnet run`, linux-x64, ReadyToRun kernel) | 163 ms | 86 ms |
| JIT host, ReadyToRun CsLinux.Core too (2026-12-20) | | 40 ms |
| go-linux (`linux.New` + `Exec`) | 68 ms | |

Under the JIT the program's own time was mostly the runtime compiling cs-linux's code, so the
CsLinux package carries CsLinux.Core compiled ahead of time (ReadyToRun) for linux-x64 and
linux-arm64, as LinuxWasm2Cs carries its kernel, and the async methods of a machine's first command
use builders of CsLinux.Core (`AsyncBuilders.cs`): the standard builders' code is generic over each
method's state machine, which ReadyToRun compiles into no image, so the JIT compiled about 13
framework methods per async method (some 170 on a first `ExecAsync`; 69 methods are JIT-compiled
in all now, mostly the program's own). Template file names are FNV-1a of the key, not SHA-256: a
process's first SHA-256 loads OpenSSL (about 3 ms). The runtime's own start (about 14 ms, as a
"hello world" takes) and exit come on top; what is left in the program over NativeAOT is mostly the
first calls into the kernel's ReadyToRun code (each method's entry is bound when first called).

The cslinux CLI (wall clock of the whole process): `cslinux -- true` 102-116 ms → 33-44 ms, and
`cslinux run alpine:3.22 true` 170-185 ms → 53-60 ms. The first machine of a kind costs its
boot plus the save, about 100 ms more, once. A machine of several CPUs, whose boot takes longer,
gains more: `cslinux --cpus 4 -- true` 274 ms → 72 ms, `--cpus 2` 247 ms → 53 ms (NativeAOT, x64
cloud container, 4 cores, 2026-12-24).

## The JITs

`MachineConfig.Jit` compiles the guest's code. Both JITs are off by
default. Under NativeAOT the BasicBlock JIT runs on Linux and Windows x64 and on Linux, Windows and macOS arm64 (on macOS where
threads can switch MAP_JIT memory between writable and executable, which macOS virtual machines cannot), where it
writes machine code itself; blocks it cannot write stay with the guest
CPU. The Region JIT and the IL path need dynamic code and are off there.

| NativeAOT, linux-x64 | interpreter | `--jit=block` |
| --- | ---: | ---: |
| shell loop, 100,000 iterations | 12.5 s | 0.87 s (14.5×) |
| `/proc/uptime` read, 20,000 times | 3.35 s | 0.27 s (12.6×) |
| `seq 100000 \| sort -r` | 5.24 s | 0.78 s (6.7×) |
| `dd 16M \| sha256sum` | 2.34 s | 0.119 s (19.8×) |
| `dd 32M` to a file, `cat`, `rm` | 10.3 ms | 9.7 ms (1.06×) |
| `/bin/true` 300 times | 121 ms | 85 ms (1.43×) |

(`bench/CsLinux.Bench` published with `-p:PublishAot=true
-p:PublishReadyToRun=false`, medians of three interleaved rounds as
below. Spawning with the block JIT took 68, 85 and 99 ms in the three
rounds: this host's slow memory phases, described below.)

- `GuestJit.BasicBlock` (`--jit=block`) takes over the guest CPU's
  `kw_run` (wasm2cs's `--table-calls` routes the kernel's calls to it)
  and translates each basic block of the guest's code that has run 4
  times (8 on arm64 hosts; 16 for the IL path), with the hot blocks on its page that it branches or returns to
  (up to 32 blocks, 512 instructions). On Linux and Windows x64 it emits x64
  machine code straight into an executable arena, with sp, x30, x0-x3,
  x19, x20 and x29 kept in host registers and flags taken from the
  host's. On arm64 hosts it emits arm64 machine code: the guest's own
  instructions with their registers renamed (x0-x8, x19-x26, x28-x30 and
  sp kept in host registers, NZCV in the host's), SIMD and floating point
  run on the host's V registers where it has the features. With
  `CSLINUX_BBJIT_NATIVE=0` (and a runtime with dynamic code) it emits
  IL (`DynamicMethod`). Loads and stores go through a two-way software
  TLB of the guest's page tables, checked inline; on x64, those through sp
  or the frame pointer (x29) first try the page sp's last found, and a
  base register's in a loop that leaves or steps it the page its last
  found, with one compare. The x64 load or store then addresses the page
  plus the offset in it (`[page + offset]`), without adding them first,
  and the TLB's set comes from one BMI2 `rorx` where the host has it
  (`CSLINUX_BBJIT_BMI2=0`: not). Loads, or stores, one after another
  through one base register within 256 bytes share one look-up: the
  first tests that the group's bytes lie in the page it found (else it
  runs alone and the block is left after it), the others take their
  offset in that page from the base register (`CSLINUX_BBJIT_GROUP=<bytes>`
  sets the span, 0 turns groups off). AdvSIMD,
  floating point and crypto instructions are SSE, FMA3, AES-NI, PCLMULQDQ
  (PMULL, CRC32), SHA-NI and `rorx` (SHA-512) code on x64; for the rarer
  forms, and for the rounds of SHA-1 and SHA-256 on a host without
  SHA-NI, it calls out to a C# implementation on the same registers (FPCR other than the default
  goes to the guest CPU). FPSR's exception flags are kept: they are the
  host's own, which each entry to and exit from translated code moves
  from and to FPSR (one difference: x64 tells underflow after rounding and Arm
  before, so a result rounded up to the least normal number underflows
  only on Arm). What
  it does not translate (compare-and-swap of pairs, CASP; system
  instructions; faults and system calls) runs on the guest CPU. Native
  code is made and checked on threads of their own while the guest CPU
  runs the block (three per guest CPU with four or more host CPUs on x64,
  two with one guest CPU on arm64, else one; `CSLINUX_BBJIT_WORKERS=<n>`
  sets the count, `CSLINUX_BBJIT_ASYNC=0` makes it on the guest's thread;
  an idle worker sleeps at once: polling the queue for 500 µs first, as
  it did, doubled the host CPU an SDK `dotnet new` + `build` took and
  made it no faster, two machines side by side 10-20% slower;
  `CSLINUX_BBJIT_POLL=<µs>` polls), a block the CPU keeps coming back to
  before it is made going to the front of their queue; IL blocks (those it refuses) are compiled on the
  thread pool, the busiest first. Until its native code is ready, a block
  runs on a first tier in cslinux: the integer instructions, branches,
  loads and stores (general and SIMD&FP registers, LSE atomics), and the
  AdvSIMD and floating point instructions the x64 code calls out for, as
  the translator decodes them, on the native
  code's registers and TLB, with the guest CPU for any other instruction
  (an entry into the guest CPU costs about a microsecond on cold code;
  `CSLINUX_BBJIT_INTERP=0` leaves those blocks to the guest CPU, `only`
  translates nothing, which tests use). `CSLINUX_BBJIT_VERIFY` checks
  translations against the guest CPU while a workload runs (shadow runs,
  below).
  `CSLINUX_BBJIT_TRACE=1` prints a summary at exit without changing the code;
  `CSLINUX_BBJIT_EXITCOUNTS=1` adds the translated code's own counts of entries and exits by kind
  to it, which changes the code (links into a region's own page are no longer bare jumps).
  `Machine.JitStats` splits the guest's instructions into native, first tier
  (`FirstTierInstructions`) and the guest CPU's (`InterpretedInstructions`).
  `CSLINUX_BBJIT_FALLBACKS=<file>` writes the instructions left to the
  guest CPU, by word and count, when the process exits. Machine
  code is checked before it runs (below; `CSLINUX_BBJIT_CHECK=0`
  turns the check off), and `CSLINUX_BBJIT_A64DRY=1` on x64 also
  translates every region to arm64 code and checks it, without running
  it, to test the arm64 back end on an x64 machine.
  With `--cpus` 2 or more the guest CPUs share one code arena
  (`CSLINUX_BBJIT_ARENA=cpu` gives each CPU its own): a CPU
  runs the code another made for the same instructions of the same page
  once it reaches them, instead of making its own. The code finds the
  CPU's jump cache and link slots at fixed offsets past its state, links
  across pages through those slots, and is guarded only when its page
  changes. A full arena is replaced by a new one (each CPU moves over at
  its next reset; `MachineConfig.JitCodeBytes` sets the size, below). On
  `--cpus 4`: node runs that land on a CPU that has not run node yet take
  0.55-0.75 s instead of 0.9-1.1 s, and SDK `dotnet new` / `build` took
  22.1 / 25.9 s instead of 25.6 / 29.0 s. One guest CPU pinned with
  `taskset` is about 3% slower (cross-page links go through the slots).
  On an arm64 Mac mini (`--cpus 4`) a CPU that has not run node yet took
  0.38-0.41 s instead of 0.77-0.80 s, and SDK new + build took 16.6 s
  instead of 26.2 s.
  A switch of address space (`kw_set_pgd`) makes every page's translations wait for a check
  before they run again: a walk of the page tables and a compare of the lines they were made
  from. With one guest CPU, back in an address space, the pages it checked in its last turns are
  walked at once instead, and those that map what they did, with no flush of that virtual page
  since in any address space, run again with only their first and last lines compared: a page still mapped
  where it was is not freed, and its code changes only by stores that translated code catches or
  an IC IVAU reports (CTR_EL0.DIC is 0). `CSLINUX_BBJIT_RESTORE=0` turns this off. A pipe
  ping-pong between two processes over 1,500 code pages went from 2.3-3.9 to 0.6-0.9 s; SDK
  console new + build + run with the MSBuild server alive from 130 to 105-112 s on a cloud x64
  box.
  Translations are kept per mapping of a virtual page: when a virtual page maps another
  linear page (another process's code at the same address: with no ASLR, every PIE program
  loads at the same base), the translations made from the page it mapped before are put
  aside, not dropped, and run again once that mapping is back and its page compares
  unchanged (`CSLINUX_BBJIT_PARK=0` drops them as before; on `--cpus` 2 or more with a
  shared arena they are dropped too). On a cloud x64 box, a Debian loop of 100
  `ls /usr/bin | grep -c a | cat` pipelines went from 0.83-0.92 to 0.32-0.38 s (72k to 10k
  translations), a 6-stage `seq | sed | grep | cut | sort | uniq` pipeline from 0.52-0.57
  to 0.39-0.42 s, and a pipe ping-pong between two processes that call 256 functions each
  at the same addresses with different code from 410-470 to 85 µs a round trip (kwemu:
  106 µs). SDK console and node runs are unchanged.
- `GuestJit.Region` (`--jit`) compiles regions of hot code: once a
  block has run 2^17 instructions, the guest CPU translates it with the
  hot blocks it branches to into a small integer-only WebAssembly
  module, which the host compiles to IL and puts straight into the
  kernel's function table. On a machine of at most 4 GiB, a guest
  address cut to 32 bits plus the memory's 4 GiB guard cannot leave the
  reservation, so most accesses need no check; a larger machine's are
  checked. Floating-point, SIMD and system instructions call kwemu's own
  functions through the kernel's table, and an exit to another compiled
  region jumps straight to it (a .NET tail call; `CSLINUX_JIT_CHAIN=0`
  turns both off, as go-linux offers them: caps 1). kwemu also counts
  these chained exits towards growing a region, so a region along them
  is compiled again and again for longer: `sha256sum` right after the
  shell loop takes about 5% longer (254 → 268 ms; run alone, no change),
  while the loop, `/proc/uptime` and sort take 10–15% less. Regions too big for .NET to optimize are refused and
  interpreted. `Machine.JitStats` counts what it did. Each region .NET
  compiles would hold back its recompiling of the kernel's hot methods
  (it waits for 100 ms without a new method), so the CLI and the bench
  set `System.Runtime.TieredCompilation.CallCountingDelayMs` to 0.

### Reading the clock and crypto in translated code

A guest reads the time by MRS CNTVCT_EL0 (the vDSO's `clock_gettime`, which Go's runtime calls all the
time). The counter is the number of instructions the guest ran, which translated code knows from the
budget it charges, so it makes the number itself: exactly kwemu's, also in deterministic runs.

OpenSSL's own `openssl speed -evp`, 16 KiB blocks, MB/s, one guest CPU on a cloud x64 box (Xeon with
AES-NI but no SHA-NI), with NativeAOT; and a loop of nothing but clock reads:

| | before | now |
| --- | ---: | ---: |
| AES-128-GCM | 20 | 188 |
| SHA-512 | 23 | 180 |
| SHA-1 | 24 | 106 |
| SHA-256 | 22 | 54 |
| 7.8 million reads of CNTVCT_EL0 | 1.92 s | 0.70 s |

`CSLINUX_BBJIT_AES=0` and `CSLINUX_BBJIT_SHA=0` leave the hosts' instructions out.

### The memory of the block JIT's code

Machine code is about 100 bytes for each guest instruction on x64, and it is kept until a guest page
changes or a machine stops. `MachineConfig.JitCodeBytes` (`cslinux --jit-memory <MiB>`) bounds it: 64
MiB to 1 GiB, the default. The memory is reserved whole and taken page by page as code is made, so a
lower bound changes nothing for a guest that never reaches it. With `--cpus` 2 or more it is one bound for
all the guest CPUs together. An arena that is full is dropped whole and what still runs is translated
again (go-linux drops the oldest 32 MiB). `Machine.JitStats` has the code's size (`CodeBytes`) and how
often it was dropped (`Resets`). `dotnet new console`, `restore` and `build` with the .NET 10 SDK, one
guest CPU, on a cloud x64 box:

| Bound | Dropped | new | restore and build |
| --- | --- | --- | --- |
| 1024 MiB | 0 times | 14 s | 121 s |
| 256 MiB | 3 | 15 s | 116 s |
| 128 MiB | 12 | 15 s | 130 s |
| 64 MiB | 89 | 17 s | 205 s |

One run each, so a few seconds are noise: 256 MiB cost nothing here, and below 128 MiB the
translator works more for the same code. Shells and small servers stay far below 64 MiB.

## Security and the block JIT

Both JITs are off by default because they bear on security: they run
code that the guest chose, compiled by the host. What keeps a guest
inside its machine is not the JITs' correctness alone: translated code
reaches guest memory only through the software TLB, filled from the
guest's page tables with kwemu's permission checks, and the guest's
memory lies in a reservation with guard pages on both sides, so that an
access a bug lets through faults there instead of reaching the host's
memory. The native code's arena is W^X: the same memory is mapped twice,
read-write where code is copied in and read-execute where it runs (a
memfd on Linux, a section on Windows), so no page is both writable and
executable. Every host address translated code forms is a guest page's
host address plus the offset within the page, never the guest address
plus something, so a mispredicted TLB look-up (Spectre variant 1) reaches
no further than a page past guest memory. Every translation is also
checked on its machine code before it is copied in, as go-linux's
BasicBlockJIT does (`Arm64Verifier`, `X64Verifier`): each decodes the
words or bytes itself and runs a dataflow that gives each register a
kind (guest data, the state, a TLB entry, a guest page's host address,
the V register file, a link slot, a code pointer, or secret), and proves
that only known instructions appear, that branches stay in the code or
go through link slots, the jump cache and the runtime's stubs, that loads
and stores reach only the state, the TLB, guest pages from the TLB
(stores only through a write entry) and the V registers, that the
platform, frame, link and stack registers (x18, x29, x30 and sp; rsp)
are never named (but in the call forms below), and that no host address or other secret reaches a
guest register, the flags or guest memory. Code that fails is never run
(kwemu runs the region; `CSLINUX_BBJIT_TRACE=1` prints why). An exit to
another region is a direct jump that starts out pointing at its own
unlinked path (on arm64, at its chain through the jump cache); the
dispatcher points it, and the cell its check reads, at a region it has
just found holding, and writes nothing else into code (`CSLINUX_BBJIT_DIRECT=0`: through link slots instead).
On x64 a guest call (BL, BLR) is also a host call, and a guest return
(RET) to where the innermost one returns is the host's `ret`, which the
CPU's return stack predicts (`CSLINUX_BBJIT_HOSTCALL=0`: jumps only): a
call checks rsp against a limit the entry sets (64 calls deep), pushes the
return pc (a constant) and calls out; a return compares its pc with the
top frame's and returns only if they match, to the code after the call,
which drops the pc and goes on at it. A region that keeps guest registers
in host ones across a loop stores them before the call and the return
check and takes them up again after, as an entry does
(`CSLINUX_BBJIT_POOLCALL=0`: such regions only jump). `X64Verifier` allows push, call to
a label, ret and naming rsp only in exactly these forms, with no jump
into them, and checks the code after a call as an entry: the host stack
then only ever holds checked returns, above the entry's bottom frame,
which returns to the exit; the exit drops them all. arm64 does the same
with BL and RET: the BL goes to a `stp x9, x30, [sp, #-16]!` that pushes
the frame {return pc, host return}, the word after the BL pops it, and a
return loads the top frame's pc, compares it and, if it matches, loads
x30 from the frame and returns. `Arm64Verifier` allows sp and x30 only in
these words: a BL only to a frame push and with the pop right after it,
the push and the pop nowhere else and never as a branch target, a RET only
right after the load of the frame's x30, and the return pc pushed a
constant. The guest test programs (atomics, SIMD) run under
both the translator and the interpreter in the tests and must agree. Without a JIT, no
code is made from what the guest runs.

## Checking translations against kwemu

The verifier keeps the host safe from translated code; it does not prove
that a translation computes what the guest instruction does. A wrong
translation makes the guest compute something else, quietly, and timing
decides which runs go through it (code is translated on worker threads
while kwemu runs the block). So the block JIT can check itself against
kwemu, the reference, while a workload runs, and when the two disagree
it keeps a record that reproduces the disagreement without the workload:

- **Shadow runs** (`CSLINUX_BBJIT_VERIFY`). A shadow run runs a
  translation from the current state, puts the registers and every word
  of memory it changed back, has kwemu run as many instructions, and
  compares registers, NZCV, FPCR, FPSR, the V registers, the pc it
  left at and every page it touched. The guest keeps kwemu's result, so a
  wrong translation never reaches it in a checked run. The pages are
  found through the TLB, which is emptied first, so that each page's
  first access misses and is copied before it is made (64 pages at most;
  the run then leaves for kwemu). `1` checks every block alone, `regions`
  every region, alone (no links: each comes back to the dispatcher);
  both are for debugging (about 100 times slower). `sample` (or
  `sample:N`) checks each translation's first run and one dispatcher
  entry in N (997) with links on, for normal runs (a few percent). After a
  divergence in sample mode every region is checked alone for 200,000
  entries, so that one that goes wrong again is found by itself rather
  than in a chain. On an SMP machine other CPUs write memory meanwhile,
  so only regions that write no memory are checked there, and a run
  that links on into one that stores leaves for kwemu at the store
  (putting the page back would undo other CPUs' stores); a run whose
  pages another CPU changed meanwhile is not compared, and memory is
  not compared there at all.
- **On a divergence** cslinux prints the region, its words and what
  differs, and writes a bundle (JSON: the region's words at their
  addresses, its input registers, every page it touched as it was before,
  both results, the version, host and `CSLINUX_*` settings) to
  `CSLINUX_BBJIT_BUNDLE_DIR` (default `$TMPDIR/cslinux-bbjit`).
  `CSLINUX_BBJIT_ON_DIVERGENCE` says what then: `quarantine` (default:
  that start never runs translated again and every translation is
  dropped), `report`, or `abort` (the process stops at once, for CI and
  for a run that must not go on).
- **A repro from the bundle.** `scripts/bbjit-repro.py bundle.json -o
  repro.c` writes a guest program (no libc) that maps the bundle's pages
  at their addresses, puts the region's words in place (the rest of their
  pages UDF, SVC as BRK) and runs the region from the same registers 64
  times through signal frames. The first runs go through kwemu and the
  later ones through the translation, so `cslinux --jit=block -v
  .:/r -c /r/repro` prints `DIVERGENCE` and what differs if the bug is
  still there, and `all runs agree` once it is fixed; it runs under
  qemu-aarch64 and on arm64 Linux as well. The program is the regression
  test.
- **Deterministic mode** (`CSLINUX_BBJIT_DETERMINISTIC=1`) makes code on
  the guest's thread when a block reaches the threshold (no worker
  threads, no IL on the thread pool), so that a run translates at the
  same instruction every time and a sampled check picks the same runs.
  `--deterministic` turns it on with the rest of a deterministic run.
- **Record and replay** (`--deterministic`, `--record <file>`,
  `--replay <file>`; `MachineConfig.Deterministic`,
  `DeterministicRecord` and `DeterministicReplay` in the library). A
  deterministic run takes nothing from the host's timing:
  - The guest's clocks are virtual. They advance 1 µs at each read, and
    an idle with a timer skips to the timer at once. The wall clock
    starts at 2026-01-01.
  - `random_get` is a seeded PRNG.
  - Host interrupts reach the guest only at its idles, and so do vsock
    packets, network frames, console input and display input.
  - The block JIT translates synchronously.

  The kernel preempts user code by an instruction budget, so the guest
  then runs the same instructions in the same order as long as it gets
  the same host events at the same idles. `--record` writes which idle
  took which events, with the bytes of each packet, frame and input.
  `--replay` hands the guest those items at those idles and drops the
  host's own, waiting until the host has caught up (its vsock
  connections, and the bytes of its vsock streams and frames) before each. At
  each event the replay compares the virtual time, the count of clock
  reads and a hash of every packet and frame the guest has sent with the
  recording. It ends with `cslinux: replay: same run as the recording`
  or the first event where the two differ.
  
  A recording made with `--jit=block` replays the same with
  `--jit=none`. So a failure seen once under the block JIT can be rerun
  at will, interpreted to tell a translation bug from a guest bug, and
  with shadow runs or a fix to see whether the run changes. Recordings
  cover commands, mounts, `--put`, programs, network traffic (`--allow`)
  and console and display input. The host side runs again and must make
  the same connections.

  With `--cpus` above 1, one CPU runs at a time. The baton passes to the
  next ready CPU after each slice of 65,536 kernel steps, at a
  `sched_yield`, and when a CPU waits. The kernel's `memory.atomic.wait`
  and notify go to this scheduler (wasm2cs's `IThreadScheduler` and
  `StepBudget.SliceEnd`), so the CPUs interleave the same way on every
  run. When every CPU waits, the machine takes the host's events or
  skips to the earliest timeout. An SMP recording replays the same under
  the JIT mode it was recorded with. Native code takes no kernel steps,
  so `--jit=none` passes the baton at other points.
- **Fuzzing** (`scripts/jit-fuzz.sh`, `tests/CsLinux.Tests/Guest/fuzz.c`; the
  host's readers and the guest's syscalls are fuzzed too: [fuzzing.md](fuzzing.md)).
  A guest program writes 1-12 random instructions (integer data
  processing and flags, AdvSIMD and FP of any encoding, loads, stores and
  LSE atomics on a buffer) and a RET into an executable page, and runs
  them 12 times from the same random registers, V registers, NZCV, FPCR
  and buffer: the first runs on kwemu, the later ones translated, and
  every run must match the first. A seed reproduces a failure exactly
  (`/g/fuzz <seed> <cases>`), and a failing case prints its words and
  inputs. CI runs four seeds on every change and the compat workflow 40
  new seeds a day on x64 and arm64. Its first run found that on x64 a
  condition that always holds (CSEL ..., NV) clobbered lazy flags kept in
  the host's, which a later FCCMP read.
- `scripts/jit-safety-test.sh` (CI, x64 and arm64) tests all of this
  end to end: `CSLINUX_BBJIT_INJECT=movz-dead` makes the translator get
  one instruction wrong (`tests/CsLinux.Tests/Guest/inject.c` runs it);
  shadow runs must catch it, keep the guest right, write a bundle and
  quarantine it, `abort` must stop, and the bundle's repro must show the
  divergence with the bug and agree without it. Every region of the flags
  and atomics programs and a shell workload, sampled, must show no
  divergence.

## When translated code faults

If something goes wrong with `--jit=block`, run it again with
`CSLINUX_BBJIT_VERIFY=sample` (or `regions` if it is small) and attach
the bundle; `--jit=none` runs everything on kwemu.

When translated code itself faults (Linux x64 and arm64), a signal handler
in front of the runtime's own one reports it and stops the process. A few
instructions of machine code in a page of their own send a fault whose pc
is outside every arena on to the runtime's handler (a
NullReferenceException still works). A fault in an arena is a bug in the
block JIT, never the guest's doing. It prints the arena offset, the last
16 regions the dispatcher entered, the guest registers and the host's,
writes the same to `crash-<pid>.txt` in the bundle directory, and lets the
signal end the process: a hard stop rather than a guess at a state to go
on from (`CSLINUX_BBJIT_CRASH=0`: no handler). Both views of the arena
lie between 64 KiB of no-access guard pages on Linux, so code that runs
off either end, or a write past it, faults there.
`CSLINUX_BBJIT_ON_DIVERGENCE=disable` turns translation off for the rest
of a run after one divergence.

## Threat model of the block JIT

- **What the guest controls**: all of its own code and data, including
  code written to defeat the translator (self-modifying code, code that
  races the translator, every encoding of every instruction).
- **What must hold**: the guest reaches nothing of the host process but
  its own memory and the devices cslinux gives it. Other machines in the
  same process (the Docker API, the library) stay apart. A wrong
  translation must at worst give the guest a wrong result, never host
  access.
- **What enforces it**, in order: guest memory is reached only through
  the software TLB, which is filled from the guest's page tables with
  kwemu's permission checks. Guest memory is a reservation with guard
  pages. Host addresses are page plus offset (Spectre v1). The arena is
  W^X, with two views (memfd on Linux, a section on Windows, MAP_JIT per
  thread on macOS) and guard pages on Linux. The verifier proves, on the
  machine code itself, which instructions, memory accesses and branch
  targets occur and that no secret flows to the guest; code it refuses
  never runs. Faults in the arena stop the process.
- **What is checked rather than proven**: that translations compute what
  kwemu computes. Shadow runs, the fuzzer, the guest test programs and the
  compat suites check this, and bundles and the repro make any
  disagreement reproducible.
- **What is left**: a bug in the verifier itself could let host-reaching
  code run. `cslinux run` has a second wall on Linux (the engine in a
  process of its own under Landlock and seccomp, see
  [sandbox.md](sandbox.md)); everything else has none by default. For guests
  you do not trust, use that wall (`--sandbox`), run cslinux
  under the operating system's own sandbox (a container, seccomp,
  AppArmor), or use `--jit=none`, which makes no code from what the guest
  runs. Windows and macOS have no crash handler and no arena guard pages
  yet. Where the host forbids executable memory (SELinux `execmem`,
  `vm.memfd_noexec`, Windows ACG, a hardened-runtime macOS app without
  the allow-jit entitlement), cslinux falls back to the interpreter.

## The guest's code in a virtual machine

On an arm64 host the host's instruction set is the guest's, so `--hypervisor` (`MachineConfig.Hypervisor`)
runs the guest's user code unchanged at EL0 of a virtual processor of the host's hypervisor
(`src/CsLinux.Core/Jit/Hv`), with nothing translated: Hypervisor.framework on macOS on Apple silicon,
KVM on Linux on arm64 (`/dev/kvm`). Both are the same code above a small seam (`Hypervisor.cs`,
`Hvf.cs`, `Kvm.cs`); what follows holds for both unless it says otherwise. The kernel stays where it is: the machine
holds the guest's user space alone, and it takes the same four hooks of kwemu's that the block JIT
takes (`kw_run`, `kw_set_pgd`, `kw_flush_tlb_all`, `kw_flush_tlb_range`).

- **Memory.** The kernel's linear memory is the machine's memory at IPA 0, mapped once, with no
  copy. (KVM puts it at the host address's offset in its 2 MiB block instead, and asks for
  transparent huge pages behind it, so that stage 2 can map it with 2 MiB blocks. The kernel's
  page clears write their first byte before .NET's clear reads it, since LinuxWasm2Cs 0.21.2:
  that read used to map Linux's shared huge zero page, which the writes then split into 4 KiB
  pages.) EL0's page tables (Arm's format, 4 KiB pages) are made from the guest's as accesses fault,
  with the 15 neighbours of the page in the same 64 KiB. Each address space (page table) keeps its
  tables and an ASID while others run (16 of them; the least recently used goes). The kernel's range
  flushes clear the current one's entries; since a flush does not say whose address space it is for,
  any flush makes the others look their entries up again in the guest's tables when they come back.
- **The stub.** A page of EL1 code (`HvStub.s`) loads the registers from the guest's
  `struct kw_regs`, enters EL0, and on any exception from EL0 stores them back and leaves with HVC.
  The host reads no register of the processor. KVM keeps HVC for itself (PSCI, SMCCC), so there the
  stub leaves with a store to a doorbell instead, an address in the stub's region that has no memory,
  which `KVM_RUN` returns as MMIO.
- **Exits.** SVC is the system call; a data or instruction abort that the guest's tables allow is
  a fill; DC by VA (CVAU, CVAC, CIVAC) is done. Everything else is one instruction for kwemu, which
  gives the kernel its event: faults, undefined instructions, BRK, WFI/WFE, system registers, the
  counters, and IC IVAU (after which the processor's instruction cache is emptied).
- **The budget.** Nothing counts the guest's instructions: a nanosecond counts as one, and the
  virtual timer ends a slice (the kernel's budget of 200,000 is 200 µs). A budget under 256 is
  kwemu's, exactly. An exception leaves at least one instruction of the budget for kwemu to run, so a
  host whose exits are slow (nested virtualization, an emulated processor) still makes progress.
  The budget is only the kernel's poll for interrupts and work to do. Where the kicker thread ends
  a run for an interrupt (KVM, and any machine with several CPUs), a slice may outlast it: on KVM a
  slice is 1 ms at least (`CSLINUX_HV_SLICE_US` sets it, up to 2,000), since each slice's end is an
  exit.
- **Interrupts on KVM.** The virtual machine has no interrupt controller in the kernel
  (`KVM_CAP_ARM_USER_IRQ`): when the stub's virtual timer fires, `KVM_RUN` comes back with
  `KVM_EXIT_INTR` and the timer's line in `device_irq_level`, and the processor's IRQ line is raised
  with `KVM_IRQ_LINE`, as Hypervisor.framework's vtimer exit is answered with a pending IRQ. Under
  nested virtualization (a Linux VM on an M4 Mac) neither reaches a running guest, so a kick does not
  rely on them: it is a signal to the processor's thread (SIGRTMAX-2, its handler a single RET,
  unblocked only inside `KVM_RUN` by `KVM_SET_SIGNAL_MASK`, then taken with `sigtimedwait`), which ends
  `KVM_RUN` with EINTR; where the guest is at EL0 the process makes the IRQ's entry to the stub itself
  (ELR_EL1, SPSR_EL1, pc at the vector). The machine's kicker thread sends it 50 µs past each slice
  and for another CPU's interrupt, again every 50 µs until the run ends (a kick that finds the
  processor in the stub does nothing). A host page given back to the system and mapped again needs
  nothing: KVM follows the process's own mappings.
- **Threads.** `hv_vcpu_run` must be called by the thread that made the processor, and the kernel
  calls `kw_run` from whichever task's thread runs, so a thread of its own runs the processor and
  `kw_run` hands it each run (spinning 50 µs, then asleep).
- **Several CPUs.** With `--cpus N` each CPU of the SMP kernel has a virtual processor of the one
  virtual machine, with its own thread, its own stub page and its own ASIDs (15 CPUs at most: 16 ASIDs each in 255; a
  CPU past that runs by `--jit`). The stub invalidates the TLB and the instruction cache for the
  inner shareable domain; accessed and dirty bits are set by compare-and-swap. A CPU keeps the
  tables of the address spaces it ran, and a flush reaches only the CPUs that run that address space
  now: a CPU coming back to one looks at the machine's count of flushes of it (by pgd) and of all, and
  checks its entries again when they moved. An interrupt another CPU raises (a TLB flush it waits for,
  a reschedule) ends the run at once: a thread looks at each running CPU's word of pending interrupts
  every 50 µs and makes its processor exit. On an M4 Mac mini, four shell loops in parallel take
  0.42 s on 4 CPUs (0.92 s on one); `dotnet new console` + build + run takes about 2.85 s on 4 CPUs
  (3.2 s on one), `dotnet new web` about 3.6 s (3.4 s), as the block JIT too is a little slower on
  4 CPUs for these.
- **Limits.** Not with `--deterministic`, one such machine per process. On macOS the executable
  needs the `com.apple.security.hypervisor` entitlement (an ad hoc signature does);
  `dotnet publish -r osx-arm64` on a Mac signs the binary so. On Linux the user needs read and write
  access to `/dev/kvm` (the `kvm` group), and the host must be arm64: KVM runs the guest's code on the
  host's own processor, so an x64 host cannot have the arm64 guest's. In the cloud that means a bare-metal
  arm64 instance or a virtual machine with nested virtualization; GitHub's arm64 runners have no
  `/dev/kvm`. cslinux says which of these is missing and runs the guest's code by `--jit`. `CSLINUX_HVF_TRACE=1` prints the
  exits by kind when the machine stops. `Machine.RunsInHypervisor` says whether a machine got the virtual machine.

## Benchmarks

`bench/CsLinux.Bench` runs go-linux's `BenchmarkGuest` workloads over
and over in one machine, as Go's `b.Loop()` does: each until its runs
stop getting faster (.NET recompiles the kernel's hot methods for many
seconds), then the median of its next runs, with their 10th and 90th
percentiles (`CSLINUX_BENCH_TRACE=1` prints every run, with what .NET
and the guest JIT compiled and ran during it). On x64 (4 cores, kernel
package 0.4.0, the IL path), medians of three interleaved rounds:

| | interpreter | `--jit` (region) | `--jit=block` | go-linux (arm64): RegionJIT / BasicBlockJIT |
| --- | ---: | ---: | ---: | ---: |
| shell loop, 100,000 iterations | 12.3 s | 4.11 s (3.0×) | 0.86 s (14.3×) | 2.1× / 12.8× |
| `/proc/uptime` read, 20,000 times | 3.33 s | 1.27 s (2.6×) | 0.26 s (12.9×) | |
| `seq 100000 \| sort -r` | 5.09 s | 1.93 s (2.6×) | 0.73 s (7.0×) | 1.7× / 4.1× |
| `dd 16M \| sha256sum` | 2.31 s | 0.28 s (8.1×) | 0.117 s (19.8×) | 6× / 12× |
| `dd 32M` to a file, `cat`, `rm` | 11.7 ms | 11.4 ms (1.03×) | 10.7 ms (1.09×) | — / 1.1× |
| `/bin/true` 300 times | 117 ms | 162 ms (0.72×) | 59.9 ms (1.95×) | — / 1.4× |

The long workloads repeat within 2 to 5% from round to round; the short
ones do not (block JIT spawning: 59.0, 59.9 and 92.5 ms). This machine
is a shared VM whose memory latency changes about twofold for tens of
seconds at a time (a pointer chase over 4 MiB: 25 or 55 ns an access),
and compiled guest code, which waits on memory more than the
interpreter, slows down with it: in the slow phases the block JIT runs
the same native instructions per run (11.5 million for 300 spawns) and
takes 1.5× as long, while the interpreter stays within a few percent.
The region JIT spawns processes more slowly than the interpreter: in a
short-lived process most entries into compiled code run one block and
leave, often at a system call, and the region JIT's mode of kwemu costs
about 17 ms of the 300 spawns even when no compiled code runs.
Spawning is mostly kernel work: the thread of an ended kernel task runs
the next new one (starting a thread took about 230 µs before it ran),
a task switch wakes its target on the CPU it leaves (another, idle CPU
took about 35 µs), and the TLB flush the kernel makes for each page it
maps skips pages without translations. go-linux's figures are from its
README; its JITs run only on arm64. Measured side by side with cs-linux
on the same machines, go-linux's BasicBlockJIT among them, in
[comparison/speed.md](comparison/speed.md):
on GitHub's arm64 runner cs-linux's `--jit=block` took 1.3 to 2 times
less than go-linux's BasicBlockJIT on these kinds of workloads, and 3.5
to 7.4 times less on the .NET SDK's `new`, `build` and `run`.

### Regression checks

`.github/workflows/perf.yml` runs `scripts/bench/regress.sh` on GitHub's x64 and arm64 runners: the
program of `scripts/bench/embed/cs`, built against two commits of `CsLinux.Core`, run on one runner
in turns (base, head, base, head, ...), both as NativeAOT and under the JIT (the IL with the
packages' ReadyToRun code, as an app with a `PackageReference` runs it). Two builds measured in
turns on one machine differ by a few percent, where whole runs on different runners differ by 10
to 15%. Its rows:

| row | measures |
| --- | --- |
| `first` | a new machine's first command, from a boot template (the default) |
| `boot` | the same, booting the kernel (`CSLINUX_TEMPLATE=0`) |
| `cpu-interp` | CPU-bound guest work (a shell loop, `sha256sum`) on the guest CPU's interpreter |
| `cpu-block` | the same with the block JIT |
| `web` | a Lambda Web Function's cold start: restore a snapshot of httpd, the first HTTP 200 |

A pull request that touches `src/`, the bench or the workflow is compared with its base and fails
when a row is slower by more than 15% and 3 ms, in both its time and the process's CPU time,
after a second set of runs confirms it. Every night (04:00 JST) main is compared with main a day
before and with the newest release; the tables go to the issue "Nightly performance", and a
slower row opens (or comments on) "Performance regression on main". The check came from
LinuxWasm2Cs 0.20.0 (#271): the CLI's NativeAOT ran as before, but under the JIT the interpreter
ran 3 times slower (`cpu-interp`, jit: 3.07 s before, 9.16 s after; `boot`: 144 -> 314 ms). There
the kernel runs the package's ReadyToRun code, and crossgen2 does not inline across assemblies
outside one version bubble, so the wasm64 kernel's memory-access helper (`W.Ea64G`, in
Wasm2Cs.Runtime) stayed a call in `kw_run` (1,260 of them). On a RID without the package's
ReadyToRun code the same happens through MinOpts (methods past the JIT's size limits are not
optimized); linuxwasm2cs's CI counts those calls statically (`scripts/minopts-calls`).
LinuxWasm2Cs 0.21.1 compiles the package's four assemblies as one version bubble, which brought
the JIT back (the playground sample's C# hello: 1.27 s -> 0.58 s on a cloud x64 machine).

```sh
scripts/bench/regress.sh                          # the working tree against origin/main
scripts/bench/regress.sh --base v0.1.0 --hosts jit --rows "cpu-interp web" -n 7
```

[Back to the README](../README.md)
