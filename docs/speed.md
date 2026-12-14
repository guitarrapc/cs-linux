# Speed and the guest JIT

The kernel is 15,395 wasm functions, about 53 MB of C#. Roslyn compiles it in about 75
seconds.

Use `dotnet publish` (ReadyToRun) rather than `dotnet run`. The emulator's
dispatch functions are very large, and the JIT compiles methods over its size limits
without optimization (MinOpts). ReadyToRun compiles them ahead of time with full
optimization. NativeAOT also works and produces a single binary of about 20 MB:

```
dotnet publish src/CsLinux.Cli -c Release -r linux-x64 -p:PublishAot=true -o out-aot
```

wasm2cs can also split large blocks and loops of a function into methods of their own
(`--outline <bytes>`, off by default), so that no method reaches the JIT's limits.
`WASM2CS_OUTLINE=16000 scripts/gen-kernel.sh` generates the kernel that way. Each call into
an outlined region copies the variables it uses in and out of a frame struct, which costs
more than it saves once the code is compiled ahead of time (the shell loop takes 3.8 s
with ReadyToRun), so the published build does not use it.

## Guest JIT

`MachineConfig.Jit = GuestJit.Region` (`--jit`) is go-linux's RegionJIT: once a block of guest
code has run 2^17 instructions, the guest CPU (kwemu) translates it with the hot blocks it
branches to into a small integer-only WebAssembly module, and the host compiles that to IL
(`System.Reflection.Emit.DynamicMethod`), which .NET's JIT compiles to native code. The compiled
method goes straight into the kernel's function table, with no trampoline. A 32-bit guest address
plus the memory's 4 GiB guard region cannot leave the reservation, so most memory accesses need
no check; the rest are checked against the guest's memory. Loops return to the host now and then
so a stopped machine can unwind. Modules with floating point, and regions too big for .NET to
optimize (its MinOpts limits), are refused and interpreted. `Machine.JitStats` counts what it
did. It needs dynamic code, so it is off under NativeAOT.

`MachineConfig.Jit = GuestJit.BasicBlock` (`--jit=block`) is go-linux's BasicBlockJIT: the host
takes over kwemu's `kw_run` (wasm2cs's `--table-calls` routes the kernel's calls to it through
function table slots) and translates each guest arm64 basic block that has run 16 times into a
`DynamicMethod`, together with the hot blocks on its page that it branches or returns to (up to
32 blocks, 512 instructions), branches between them being IL branches and loops staying inside
the method. The guest registers a method uses most live in IL locals, the others in memory; flags
are computed only where they are read. Loads and stores go through a two-way software TLB, checked
inline (a miss walks the guest's page tables). A block branching to translated code tail-calls it through a jump cache; a store into a
code page drops its translations. What the translator does not know (floating point, system
instructions, pair exclusives) runs on kwemu in stretches, kwemu also taking every fault and
syscall. Exclusive loads and stores run translated when they sit in one block with only register
work between, else on kwemu with its own monitor. Translations stay valid across processes: a
page's blocks are checked again (by walking the page tables) after a flush, not dropped. The blocks
are compiled on threads of the pool, the busiest first; kwemu runs a block until its code is ready.
`CSLINUX_BBJIT_VERIFY=1` runs each store-free block on both and compares.

On Linux x64 the blocks are instead translated straight to x64 machine code, in an executable
arena, when they are found hot (`Jit/Block/NativeEmitter.cs`, with its own small assembler,
`X64.cs`): sp, x30, x0-x3, x19, x20 and x29 stay in host registers throughout (a loop may borrow
the register of one it barely uses for a busier guest register), so regions hand nothing over
between them, and the instruction budget lives in a register.
Results are computed in the destination's register, flags are taken from the host's (a compare and
its `b.cond` become `cmp` and `jcc`), and the TLB check is inline with the access folded into its
addressing. Accesses through sp, and through a base register that a loop leaves alone or steps by
a constant, first compare against the page that register last found (one compare instead of a TLB
lookup). Each exit to a known pc links straight to the region there (a slot checked against a
link generation that flushes move on), returns and other indirect branches remember their last two
targets, and the rest go through a jump cache of their own (Fibonacci-hashed, so code a page apart
no longer shares entries). Arm64 hosts and `CSLINUX_BBJIT_NATIVE=0` keep the IL backend
(like the region JIT, the block JIT is off under NativeAOT).

`bench/CsLinux.Bench` runs go-linux's `BenchmarkGuest` workloads over and over in one machine,
as Go's `b.Loop()` does (`dotnet publish bench/CsLinux.Bench -c Release -r linux-x64`, then run
it with no option, `--jit` or `--jit=block`). On x64 (4 cores), once warmed up (process spawning
and files: means of repeated runs):

| | interpreter | `--jit` (region) | `--jit=block` | go-linux (arm64, its README): RegionJIT / BasicBlockJIT |
| --- | --- | --- | --- | --- |
| shell loop, 100,000 iterations | 12.2 s | 4.57 s (2.5×) | 0.91 s (13.4×) | 2.1× / 12.8× |
| `/proc/uptime` read, 20,000 times | 3.36 s | 1.33 s (2.3×) | 0.32 s (10.7×) | |
| `seq 100000 \| sort -r` | 4.77 s | 2.22 s (1.9×) | 0.91 s (5.2×) | 1.7× / 4.1× |
| `dd 16M \| sha256sum` | 2.23 s | 0.30 s (6.6×) | 0.162 s (13.8×) | 6× / 12× |
| `dd 32M` to a file, `cat`, `rm` | 18.5 ms | 19.4 ms (0.8×) | 16.1 ms (1.15×) | — / 1.1× |
| `/bin/true` 300 times | 333 ms | 315 ms (0.9×) | 269 ms (1.24×) | — / 1.4× |

(`--jit=block` on x64: the native backend. Interpreter and `--jit=block`: medians of interleaved
rounds, five for the loop and three for the others; this machine's timings vary by 10–20% from
run to run. The `--jit` column is from an earlier run, against that run's interpreter: 11.5 s,
3.0 s, 4.26 s, 2.01 s, 15.5 ms, 276 ms.) The basic blocks pass go-linux's arm64 figures for the
shell loop (13.4× against 12.8×), sha256sum (13.8× against 12×), sort and files. Process spawning,
mostly the kernel and kwemu, stays below them (1.24× against 1.4×). What remains in translated code
is mostly the soft TLB check on loads and stores whose base register moves from page to page (a
quarter of the loop's time), which go-linux, running arm64 code on arm64, does not need.

kwemu keeps forming regions as processes come and go (a few to twenty-odd per run here), and
.NET takes tens of milliseconds over each. So .NET compiles them on a thread of the pool, and
kwemu interprets a region until its code is ready. Process spawning still runs at 0.9 times
the interpreter's speed: kwemu does more work for each process with the JIT on, and .NET's own
tiering lags behind while new code keeps coming. go-linux's figures are from its README; its
JIT runs only on arm64 and was not measured here. Ours is IL, so it runs on x64 and arm64 hosts
alike.

Times measured inside the guest:

| | shell loop, 20,000 iterations | `dd 8M \| sha256sum` |
| --- | --- | --- |
| cslinux, `dotnet run` (JIT) | 3.5 s | 1.8 s |
| cslinux, JIT, kernel generated with `WASM2CS_OUTLINE=16000` | 3.8 s | 1.2 s |
| cslinux, published (ReadyToRun) | 2.2 s | 1.0 s |
| cslinux, NativeAOT (`-p:PublishAot=true`) | 2.3 s | 1.0 s |
| go-linux (wasm2go, same kernel) | 2.5 s | 1.3 s |

