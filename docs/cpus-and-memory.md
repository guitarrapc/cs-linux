# Several CPUs and giving memory back

## Several CPUs

`MachineConfig.Cpus` (CLI `--cpus`) above 1 runs the SMP kernel of the
same unkernel release (`LinuxWasm2Cs.KernelSmp`): one instance of the
kernel per CPU, on threads of its own, all on one shared memory. The
kernel's CPUs signal each other through that memory (wait and notify),
and the guest's programs run at the same time. The other CPUs come up
once boot first goes idle, so `nproc` may show 1 for a moment.

```csharp
using var vm = new Machine(new MachineConfig { Cpus = 4, Jit = GuestJit.BasicBlock });
```

| NativeAOT, linux-x64 (4-core VM), four busy shell loops of 300,000 | 1 CPU | 2 CPUs | 4 CPUs |
| --- | ---: | ---: | ---: |
| interpreter | 129 s | 64 s | 32-38 s |
| `--jit=block` | 11.1-12.0 s | 6.1-8.7 s | 3.6-3.9 s |

With `GuestJit.BasicBlock` every CPU translates the guest's code itself:
its instance's kw_run and TLB hooks go to a block JIT of its own, with
its own translations and code arena (the SMP kernel's build inlines
kw_run; LinuxWasm2Cs moves it back out into a table slot). Exclusives
and LSE atomics are host atomics, as on one CPU. On several CPUs the
translated code also orders its memory accesses for the others: DMB and
DSB (and STLR after its store) are an `mfence` on x64 where they order
stores before loads, and DMB ISH, ISHLD or ISHST around them and LDAR
and STLR on arm64. Code another CPU changed reaches a CPU at its next
return to the dispatcher (an ISB is one, as is every interrupt): IC IVAU
goes to kwemu, which drops the page's translations there, and the other
CPUs drop theirs from a shared log. Blocks the native code generator
refuses stay with kwemu there, not with the IL back end, whose exclusive
store is not a host atomic. `GuestJit.Region` applies to one CPU only.

A machine of several CPUs is saved and restored like one of a single CPU.
The kernel parks every CPU's tasks and holds the other CPUs in their idle
loop while CPU 0 hands the memory over; a restore starts CPU 0 at
`kw_resume`, and the kernel asks for the others, which the host enters at
`kw_secondary_resume`. Each CPU's tasks resume on it, so the restored
machine has the snapshot's `Cpus` (a config left at 1 takes them; another
count is refused). Snapshots after boot (JIT, linux-x64, 4 cores): 16 MiB
on 1 CPU, 23 MiB on 2, 31 MiB on 4 (each CPU has kwemu state of its
own), saved in about 50 ms, the restored machine's first answer in 80 to
100 ms.

## Limiting the processor time

`MachineConfig.CpuLimit` is the processor time a machine may use, in
processors: 0.5 is half of one, 1.5 one and a half, however many `Cpus`
use it together (0.01 to 16; as many as the machine has CPUs is no limit).
The CLI takes a fraction in `--cpus`, and gives the machine as many CPUs
as that takes; `docker run --cpus` against `cslinux dockerd` does the same.
A whole number stays what it was: that many CPUs, without a limit.

```csharp
using var vm = new Machine(new MachineConfig { Cpus = 2, CpuLimit = 1.5 });
```

The host holds the limit, as go-linux does. It reads the processor time of
each guest CPU's thread every 20 ms and charges it against an allowance of
100 ms at most, so a guest that was idle may use what the limit gives in
100 ms at once. A guest that has used more owes the rest: its CPUs stop
where the kernel is about to run user code, where they hold no lock, until
the rest is made up for or an interrupt comes. A CPU that runs only kernel
code stops where it reads the clock. The guest's clocks go on meanwhile.

- What the block JIT's workers take to translate for the machine counts
  too, and so do the host processes of direct execution and the virtual
  processors of `--hypervisor` (the last has not been measured on
  hardware). The library's own work on other threads (the network stack,
  file servers, .NET's garbage collector) does not.
- A machine with a very small limit boots slowly when it has no
  [boot template](cli.md) yet: the template's own boot has no limit.
- A restored machine has the limit of its own configuration, not the
  snapshot's.
- It goes by the host's clock, so `Deterministic` refuses it.

Processor time used by a machine whose programs never pause (NativeAOT,
linux-x64, 4 cores, over 8 s):

| Limit | 0.01 | 0.1 | 0.25 | 0.5 | 0.9 | 1.5 (2 CPUs) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| used | 0.009 | 0.100 | 0.250 | 0.501 | 0.903 | 1.53 |

## Giving memory back

The host process takes a page of the guest's memory when the guest first
touches it, and keeps it after the guest frees it (a deleted file of a
tmpfs, a program that ended). `vm.TrimMemoryAsync()` gives the memory
behind the guest's free pages back to the operating system: the kernel
brings its tasks to rest as for a snapshot, lists the pages its
allocator holds free, and the host discards them (`madvise` on Linux);
they read as zeros and take memory again when the guest next uses them.
The guest is paused for a few milliseconds, and its file cache stays.
`MachineConfig.TrimInterval` (CLI `--trim <seconds>`) trims
periodically, and `vm.TrimStatistics` counts what was given back.

```csharp
var trim = await vm.TrimMemoryAsync(); // trim.FreeBytes, trim.DiscardedBytes
```

### Free page reporting

A machine also offers the guest a virtio balloon for free page reporting
(`MachineConfig.FreePageReporting`, on by default; CLI
`--no-free-page-reporting` turns it off), the way nwtgck/kakuji and
mayuki/Rulidot give memory back: the kernel's `virtio_balloon` driver
reports blocks of free memory while the guest runs, and the host
discards them at once, with no pause. As kakuji tunes it, the blocks are
256 KiB (`page_reporting.page_reporting_order=6`) and are reported half a
second after they come free (`page_reporting.page_reporting_delay_ms=500`);
`--cmdline` can set either otherwise. `vm.FreePageReporting` counts the
reports and what they gave back. A snapshot keeps the balloon's state, and
a restored machine offers it again.

The release kernel is built without the `virtio_balloon` driver
(unkernel's `kw_defconfig`), so it does not bind the device and nothing is
reported yet: until an unkernel release enables it, trims are the way to
give memory back ([#235](https://github.com/guitarrapc/cs-linux/issues/235)).

[Back to the README](../README.md)
