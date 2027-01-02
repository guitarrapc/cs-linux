using System.Diagnostics;
using Wasm2Cs.Runtime;
using KernelModule = LinuxWasm2Cs.Kernel;

namespace CsLinux;

/// <summary>
/// A Linux machine inside the .NET process: unkernel's Linux kernel (an arm64 Linux with an
/// emulated CPU, built for WebAssembly), translated into C# by wasm2cs.
/// </summary>
public sealed unsafe partial class Machine : IDisposable
{
    private const ulong PageSize = 65536;
    /// <summary>Pages of memory the kernel image declares (the UP kernel's; the SMP kernel's is <see cref="SmpKernelImagePages"/>).</summary>
    private const ulong KernelImagePages = LinuxWasm2Cs.KernelBundle.ImagePages;

    /// <summary>The most memory a machine takes, in 64 KiB pages: the kernels' memory maximum (64 GiB
    /// for the wasm64 kernels).</summary>
    internal const ulong MaxMemoryPages = LinuxWasm2Cs.KernelBundle.MaxPages;

    private readonly MachineConfig _config;

    internal MachineConfig Config => _config;
    private readonly LinearMemory _memory;
    /// <summary>The UP kernel; null when the machine runs the SMP kernel (<see cref="MachineConfig.Cpus"/> above 1).</summary>
    private readonly KernelModule? _kernel;
    /// <summary>The address of the kernel's wasm_host_irqs word (CPU 0's word of pending interrupts).</summary>
    private readonly uint _irqWord;
    private readonly Host _host;
    private readonly Tasks _tasks;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly TaskCompletionSource<MachineExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _done = new();
    private readonly object _inputLock = new();
    private readonly Queue<byte> _input = new();
    private readonly VsockHost _vsock;
    private readonly List<Disk> _disks;
    private readonly Queue<byte[]> _toGuest = new();
    private int _started;
    private CancellationTokenRegistration _runCancel;
    private readonly Jit.JitHost _jit;
    private readonly CsLinux.Jit.Block.BlockCpu? _blocks;
    private readonly CsLinux.Jit.Hv.HvCpu? _hv;
    private readonly CsLinux.Jit.Direct.DirectCpu? _direct;
    /// <summary>Whether the SMP kernel's CPUs are virtual processors (<see cref="SmpCpus.InstallHv"/>).</summary>
    private readonly bool _smpHv;
    private int _pendingIrqs;
    private readonly GuestDisplay? _display;
    private readonly GuestSound? _sound;
    private readonly GuestShm? _shm;
    private readonly CsLinux.Virtio.VirtioHost? _virtio;
    private readonly CsLinux.Virtio.VirtioBalloon? _balloon;
    private readonly CsLinux.Viewer.GlRelay? _gl;
    private readonly CsLinux.Viewer.PageVsock? _va;
    private readonly CsLinux.Viewer.PageVsock? _wayland;
    private readonly CsLinux.Viewer.PageGpuLink? _gpuLink;
    private Exception? _fault;

    public Machine(MachineConfig? config = null) : this(config ??= new MachineConfig(), BootTemplates.For(config))
    {
        _fromTemplate = _restoredFrom != null;
    }

    /// <summary>Whether the machine started from a template (<see cref="MachineConfig.BootTemplate"/>) instead of booting.</summary>
    public bool StartedFromTemplate => _fromTemplate;
    private readonly bool _fromTemplate;

    private Machine(MachineConfig config, MachineSnapshot? snapshot)
    {
        _config = config;
        _restoredFrom = snapshot;
        ulong pages = ((snapshot?.MemoryBytes ?? _config.MemoryBytes) + PageSize - 1) / PageSize;
        // A restored machine has the saved one's CPUs (Restore checks the config against them).
        _cpus = snapshot?.Cpus ?? _config.Cpus;
        if (_config.JitCodeBytes is < CsLinux.Jit.Block.NativeCode.MinSize or > CsLinux.Jit.Block.NativeCode.MaxSize) throw new ArgumentException("JitCodeBytes must be 64 MiB to 1 GiB");
        if (!Enum.IsDefined(_config.Jit)) throw new ArgumentOutOfRangeException(nameof(MachineConfig.Jit), _config.Jit, "not a GuestJit");
        if (_cpus is < 1 or > MaxCpus) throw new ArgumentException($"Cpus must be 1 to {MaxCpus}");
        CpuTimeLimit.Check(_config.CpuLimit);
        if (_config.CpuLimit is not null && IsDeterministic(_config)) throw new ArgumentException("MachineConfig.CpuLimit does not work with Deterministic: it goes by the host's clock");
        bool smp = _cpus > 1;
        bool process = _config.Sandbox == MachineSandbox.Process;
        if (!Enum.IsDefined(_config.Sandbox)) throw new ArgumentOutOfRangeException(nameof(MachineConfig.Sandbox), _config.Sandbox, "not a MachineSandbox");
        if (process) CheckSandbox(_config, IsDeterministic(_config));
        if (_config.Deterministic || Environment.GetEnvironmentVariable("CSLINUX_DETERMINISTIC") == "1")
        {
            ulong seed = ulong.TryParse(Environment.GetEnvironmentVariable("CSLINUX_DETERMINISTIC_SEED"), out ulong env) ? env : _config.DeterministicSeed;
            _det = new DeterministicClock(seed, Math.Max(1, _config.DeterministicClockStepNs), _config.DeterministicEpoch);
            CsLinux.Jit.Block.BlockCpu.s_deterministic = true;
            if (smp) _detSmp = new DeterministicSmp(this);
        }
        else if (_config.DeterministicRecord != null || _config.DeterministicReplay != null) throw new ArgumentException("DeterministicRecord and DeterministicReplay need Deterministic");
        ulong imagePages = smp ? SmpKernelImagePages : KernelImagePages;
        if (pages < imagePages) throw new ArgumentException($"MemoryBytes is below the kernel image size ({imagePages * PageSize} bytes)");
        if (pages > MaxMemoryPages) throw new ArgumentException($"MemoryBytes is above {MaxMemoryPages * PageSize >> 30} GiB");
        // Side-effect-free config checks come before anything is opened or joined: a constructor
        // that throws is never Disposed, so a check that fired after StartNetwork used to leave the
        // half-made machine on its network (no instance to Leave with).
        if (_config.DisplayVncPort is { } vnc)
        {
            if (_config.Display is null) throw new ArgumentException("MachineConfig.DisplayVncPort needs a Display");
            if (_config.Deterministic) throw new ArgumentException("MachineConfig.DisplayVncPort: a connection from the host is not deterministic");
            if (vnc is <= 0 or > 65535) throw new ArgumentException($"MachineConfig.DisplayVncPort: {vnc} is no port");
        }
        if (_config.Gpu && _config.Display is null) throw new ArgumentException("MachineConfig.Gpu needs a Display");
        if (_config.Gl && _config.Display is null) throw new ArgumentException("MachineConfig.Gl needs a Display");
        if (_config.Va && !_config.Gpu) throw new ArgumentException("MachineConfig.Va needs Gpu");
        if (_config.Wayland && _config.Display is null) throw new ArgumentException("MachineConfig.Wayland needs a Display");
        // An image is the first disk (/dev/wda), before the configured ones.
        _disks = _config.Image is { } image ? [new Disk(image.OpenFileSystem(), readOnly: true), .. _config.Disks] : [.. _config.Disks];
        if (_disks.Count + _config.Volumes.Count > 16) throw new ArgumentException("the kernel takes at most 16 disks, an image's and the volumes included");
        ResolveVolumes();
        ResolveMounts();
        ResolvePrograms();
        if (_config.Network.Join is null && (_config.Network.Name != null || _config.Network.Aliases.Count > 0 || _config.Network.Disconnected))
            throw new ArgumentException("Network.Name, Aliases and Disconnected are a machine's on a network it joins: Network.Join is not set");

        if (process)
        {
            // The engine is another process: this one keeps the devices and has no memory, kernel or CPU.
            _memory = null!;
            _host = null!;
            _tasks = null!;
            _jit = null!;
            SandboxMemoryBytes = pages * PageSize;
            _vsock = new VsockHost(DeliverVsock);
            try
            {
                StartNetwork();
                _engine = new CsLinux.Sandbox.EngineProcess(this, _config, snapshot, _disks, SandboxMemoryBytes, _cpus, _net != null);
                if (snapshot is not null) _vsock.ContinuePorts(snapshot.Vsock.NextPort);
                if (snapshot is { Vsock.Ready: true }) _vsock.GuestReady(snapshot.Vsock.GuestCid, snapshot.Vsock.MaxPacket);
                // (The engine was not asked where this host cannot: it would only find the same.)
                if (_config.DirectExecution && !RunsDirectly) DirectLack ??= CsLinux.Jit.Direct.DirectCpu.WhyNot()?.ToString();
                SayDirectLack();
            }
            catch
            {
                try { _config.Network.Join?.Leave(this); } catch { }
                _net?.Close();
                _vsock.Close();
                foreach (var d in _disks) { try { d.Stream.Dispose(); } catch { } }
                foreach (var (_, disk) in _volumes) { try { disk.Stream.Dispose(); } catch { } }
                throw;
            }
            return;
        }

        // The kernel imports its memory: the host decides its size, and the kernel sizes its RAM
        // from memory.size at boot. The reservation is the configured size, so the kernel cannot
        // grow it further, followed by the guard region the unchecked translation relies on.
        // The SMP kernel's memory is shared: one instance of the kernel per CPU runs on it.
        try
        {
        _memory = new LinearMemory(imagePages, MaxMemoryPages, reservePages: pages, guarded: true, shared: smp, is64: LinuxWasm2Cs.KernelBundle.Memory64) { Scheduler = _detSmp };
        _vsock = new VsockHost(DeliverVsock);
        // (In an engine's process the network is the machine's process's.)
        if (Port is null) StartNetwork();
        _display = _config.Display is { } size ? new GuestDisplay(this, size) : null;
        _sound = _config.Sound ? new GuestSound(this) : null;
        _shm = _config.Shm || _config.Wayland ? new GuestShm(this) : null;
        // A snapshot whose kernel bound the balloon's driver resumes with it, whatever the config says.
        bool balloon = snapshot?.Balloon != null || (snapshot == null && _config.FreePageReporting);
        if (_config.Gpu || balloon)
            _virtio = new CsLinux.Virtio.VirtioHost(new CsLinux.Virtio.LinearMemoryView(_memory), () => RaiseIrqs(1 << CsLinux.Virtio.VirtioHost.Irq));
        if (_config.Gpu)
        {
            // With Gl, 3D too: virglrenderer in the viewer page renders and presents.
            if (_config.Gl) _gpuLink = new CsLinux.Viewer.PageGpuLink();
            var gpu = new CsLinux.Virtio.VirtioGpu(_virtio!.Memory, _display, _gpuLink is null ? null : new CsLinux.Virtio.VirglBackend(_gpuLink, _virtio.Memory));
            gpu.ConfigChanged = () => _virtio.ConfigChanged(gpu);
            _virtio!.Add(gpu);
        }
        if (balloon)
        {
            _balloon = new CsLinux.Virtio.VirtioBalloon(DiscardFree);
            _virtio!.Add(_balloon);
        }
        if (_config.Gl)
            _gl = new CsLinux.Viewer.GlRelay(this);
        if (_config.Va)
            _va = new CsLinux.Viewer.PageVsock(this, CsLinux.Viewer.PageVsock.VaPort);
        if (_config.Wayland)
            _wayland = new CsLinux.Viewer.PageVsock(this, CsLinux.Viewer.PageVsock.WaylandPort);
        _host = new Host(this, _config);
        // The region JIT hooks the UP kernel's CPU only; the block JIT hooks every CPU's instance
        // (its kw_run and TLB hooks in the instance's function table).
        _jit = new Jit.JitHost(this, !smp && _config.Jit == GuestJit.Region);
        _limit = CpuTimeLimit.For(_config.CpuLimit, _cpus);
        _tasks = new Tasks(this);
        if (smp)
        {
            _smp = new SmpCpus(this, _host, _cpus, resume: snapshot != null);
            _irqWord = _smp.Start();
            if (_detSmp != null) _detSmp.IrqWord = (nint)(_memory.Base + _irqWord);
        }
        else
        {
            // A restored machine's instance skips the data segments: the snapshot's memory replaces them.
            _kernel = new KernelModule(new KernelModule.Imports
            {
                Unkernel = _host,
                WasiSnapshotPreview1 = _host,
                Env_Memory = _memory,
            }, snapshot != null ? Wasm2Cs.Runtime.InstanceInit.Resume : Wasm2Cs.Runtime.InstanceInit.Full);
            _irqWord = (uint)_kernel.wasm_host_irqs;
            _retFromFork = _kernel.ret_from_fork;
        }
        if (_memory.Grow(pages - imagePages) < 0)
            throw new OutOfMemoryException($"cannot give the guest {pages * PageSize} bytes of memory");
        if (_config.Hypervisor)
        {
            if (_config.Deterministic) Console.Error.WriteLine("cslinux: --hypervisor is not deterministic; the guest's code runs as without it");
            else if (smp) _smpHv = _smp!.InstallHv(0, _config.Jit == GuestJit.BasicBlock);
            else _hv = CsLinux.Jit.Hv.HvCpu.Install(this);
            if (_config.DirectExecution) DirectLack = "MachineConfig.Hypervisor was asked for too";
        }
        else if (_config.DirectExecution && _det != null) DirectLack = "a deterministic machine counts instructions, which the host's processor does not";
        else if (_config.DirectExecution)
        {
            if (!smp) _direct = CsLinux.Jit.Direct.DirectCpu.Install(this, _config.Jit == GuestJit.BasicBlock, out _blocks);
            else if (_smp!.InstallDirect(_config.Jit == GuestJit.BasicBlock)) _direct = _smp.Direct;
        }
        if (_config.Jit == GuestJit.BasicBlock && _hv == null && !_smpHv && _direct == null && _blocks == null)
        {
            if (smp) _smp!.InstallBlocks(0);
            else _blocks = CsLinux.Jit.Block.BlockCpu.Install(this);
        }
        else if (_config.Jit == GuestJit.None && _hv == null && _direct == null && !_smpHv && !smp && !_config.Deterministic && s_decodedInterpreter)
        {
            // CSLINUX_INTERP=decoded (opt-in): cslinux's interpreter of decoded forms instead of
            // kwemu's (which still runs every instruction it has no form for). One CPU only.
            _blocks = CsLinux.Jit.Block.BlockCpu.InstallInterpreter(this);
        }
        if (smp)
        {
            _smp!.KeepCounter0InStep();
            _smp.LimitCpu0();
        }
        else if (_tasks.Use is { } use)
        {
            use.Elsewhere = _hv is { } hv ? hv.TakeProcessorTime : _direct is { } direct ? direct.TakeProcessorTime : null;
            use.HookRun(_kernel!.__indirect_function_table, (uint)CsLinux.Jit.Block.BlockCpu.KwRunSlot);
        }
        // (All but the kernel's image is still zeros, and with a snapshot that is replaced.)
        _direct?.TakeMemory(snapshot != null ? 0 : imagePages * PageSize);
        if (snapshot != null) ApplySnapshot(snapshot);
        SayDirectLack();
        }
        catch
        {
            // A later failure must not leave the half-made machine on its network or holding its
            // reservation, disks and threads: the thrown-from constructor is never Disposed.
            try { _config.Network.Join?.Leave(this); } catch { }
            _net?.Close();
            _vsock?.Close();
            _smp?.Interrupt();
            _kernel?.Interrupt();
            _direct?.Free();
            _memory?.Dispose();
            foreach (var d in _disks) { try { d.Stream.Dispose(); } catch { } }
            foreach (var (_, disk) in _volumes) { try { disk.Stream.Dispose(); } catch { } }
            throw;
        }
    }

    private static readonly bool s_decodedInterpreter = Environment.GetEnvironmentVariable("CSLINUX_INTERP") == "decoded";

    /// <summary>The most CPUs a machine has (the SMP kernel's NR_CPUS).</summary>
    public const int MaxCpus = 16;

    /// <summary>The least processor time a machine can be limited to (<see cref="MachineConfig.CpuLimit"/>).</summary>
    public const double MinCpuLimit = 0.01;

    /// <summary>What <see cref="MachineConfig.CpuLimit"/> leaves the machine, or null for no limit.</summary>
    internal CpuTimeLimit? CpuLimit => _limit;
    private readonly CpuTimeLimit? _limit;

    /// <summary>
    /// A guest CPU that is stopped for the limit waits until its <paramref name="word"/> of pending
    /// interrupts is set (true), or the time has passed. It may return early.
    /// </summary>
    internal bool WaitForInterrupt(int* word, long waitNs)
    {
        if (_smp != null)
        {
            // The kernel's own CPUs and the host set the word and notify it (RaiseIrqs).
            Atomics.WaitWhile(_memory, (byte*)word, () => Volatile.Read(ref *word) == 0 && !Exited, waitNs);
        }
        else
        {
            DeliverIrqs();
            if (*word != 0) return true;
            IdleWait(0, waitNs);
            DeliverIrqs();
        }
        return Volatile.Read(ref *word) != 0;
    }

    /// <summary>Pages of memory the SMP kernel image declares.</summary>
    private const ulong SmpKernelImagePages = LinuxWasm2Cs.KernelBundle.SmpImagePages;

    /// <summary>The CPUs of the SMP kernel; null for the UP kernel.</summary>
    private readonly SmpCpus? _smp;

    /// <summary>A token for <see cref="IdleWait"/>, taken before the idle looks for ready events.</summary>
    internal int IdleToken() => _smp?.IdleToken() ?? 0;

    /// <summary>
    /// The kernel's idle in the host (CPU 0's poll_oneoff): until a host event, an interrupt, a stop,
    /// or <paramref name="waitNs"/> (negative: none) passes.
    /// </summary>
    internal void IdleWait(int token, long waitNs)
    {
        if (_smp != null)
        {
            _smp.Idle(token, waitNs);
            return;
        }
        if (waitNs == 0 || Port?.Pump is { } pump && IdleOnPump(pump, waitNs)) return;
        IdleBlocked = true;
        if (waitNs < 0) _wake.Wait(_done.Token);
        else _wake.Wait(TimeSpan.FromTicks(Math.Max(1, waitNs / 100)), _done.Token);
        IdleBlocked = false;
    }

    /// <summary>Host interrupt lines: bits of the kernel's wasm_host_irqs word.</summary>
    private const int IrqVsock = 6;

    internal LinearMemory Memory => _memory;

    /// <summary>Whether the guest's code runs in a virtual machine of the host's (<see cref="MachineConfig.Hypervisor"/> took).</summary>
    public bool RunsInHypervisor => _hv != null || _smpHv;

    /// <summary>
    /// Whether the guest's user code runs on the host's own processor, in host processes
    /// (<see cref="MachineConfig.DirectExecution"/> took). A machine that asked for it and runs
    /// without says why on the standard error stream, once, when it is made.
    /// </summary>
    public bool RunsDirectly => _direct != null || _engineDirect;

    /// <summary>The engine's process (<see cref="MachineSandbox.Process"/>) said that it runs the guest's code so.</summary>
    private bool _engineDirect;

    /// <summary>Why a machine that asked for <see cref="MachineConfig.DirectExecution"/> runs without it, or null.</summary>
    internal string? DirectLack { get; set; }

    /// <summary>The engine's answer, in the process that made the machine.</summary>
    internal void EngineSaidDirect(bool runs, string? lack) => (_engineDirect, DirectLack) = (runs, lack);

    /// <summary>Says why direct execution, asked for, did not take. Not in the engine's process, which tells its maker.</summary>
    private void SayDirectLack()
    {
        if (!_config.DirectExecution || RunsDirectly || _config.EnginePort != null) return;
        Console.Error.WriteLine($"cslinux: direct execution: {DirectLack ?? "it did not start"}; the guest's code runs as without it");
    }

    /// <summary>What runs the guest's code in host processes (<see cref="MachineConfig.DirectExecution"/>), or null.</summary>
    internal CsLinux.Jit.Direct.DirectCpu? Direct => _direct;
    /// <summary>Those of the guest CPUs that have started, one each.</summary>
    internal IEnumerable<CsLinux.Jit.Direct.DirectCpu> Directs => _smp != null ? _smp.Directs : _direct != null ? [_direct] : [];

    /// <summary>The guest's display and input devices; null without <see cref="MachineConfig.Display"/>.</summary>
    public GuestDisplay? Display => _display;

    /// <summary>The guest's sound card; null without <see cref="MachineConfig.Sound"/>.</summary>
    public GuestSound? Sound => _sound;

    /// <summary>The guest's shmem files, read and written in place; null without <see cref="MachineConfig.Shm"/>.</summary>
    public GuestShm? Shm => _shm;

    internal CsLinux.Virtio.VirtioHost? Virtio => _virtio;
    internal CsLinux.Viewer.GlRelay? Gl => _gl;
    internal CsLinux.Viewer.PageVsock? Va => _va;
    internal CsLinux.Viewer.PageVsock? Wayland => _wayland;
    internal CsLinux.Viewer.PageGpuLink? GpuLink => _gpuLink;
    internal Jit.JitHost Jit => _jit;

    /// <summary>What the guest CPU's JIT has done (<see cref="MachineConfig.Jit"/>).</summary>
    public GuestJitStats JitStats => _engine != null ? _engine.Stats().Jit
        : _config.Jit != GuestJit.BasicBlock ? _jit.Stats
        : _smp != null ? _smp.BlockStats()
        : _blocks?.Stats(true) ?? new GuestJitStats(false, 0, 0, 0, 0, 0, TimeSpan.Zero);
    internal IReadOnlyList<Disk> Disks => _disks;
    internal VsockHost Vsock => _vsock;
    internal Tasks Tasks => _tasks;
    /// <summary>The UP kernel; the guest JIT's hooks use it, and it is never asked for on an SMP machine.</summary>
    internal KernelModule Kernel => _kernel ?? throw new InvalidOperationException("the machine runs the SMP kernel");
    internal Action<long, long> RetFromFork => _retFromFork!;
    private readonly Action<long, long>? _retFromFork;

    /// <summary>The guest's CPUs (<see cref="MachineConfig.Cpus"/>).</summary>
    public int Cpus => _cpus;
    private readonly int _cpus;
    internal SemaphoreSlim Wake => _wake;
    internal CancellationToken Done => _done.Token;
    public bool Exited => _done.IsCancellationRequested;

    /// <summary>Nanoseconds since the machine was made: the kernel's monotonic clock.</summary>
    internal ulong MonotonicNs => _det != null ? _clockOffsetNs + _det.Now : _clockOffsetNs + (ulong)(_clock.ElapsedTicks * (1_000_000_000.0 / Stopwatch.Frequency));

    /// <summary>Virtual time and seeded randomness (<see cref="MachineConfig.Deterministic"/>); null for host time.</summary>
    internal DeterministicClock? Det => _det;
    private readonly DeterministicClock? _det;
    private readonly DeterministicSmp? _detSmp;
    internal DeterministicSmp? DetSmp => _detSmp;

    /// <summary>Whether host interrupts wait for the guest's idle (<see cref="MachineConfig.Deterministic"/>).</summary>
    internal bool IrqsPending => Volatile.Read(ref _pendingIrqs) != 0;

    /// <summary>Boots the kernel and completes when it powers off, panics or is stopped.</summary>
    public Task<MachineExit> RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("a machine runs once");
        // Kept and disposed at shutdown: a long-lived token (an ASP.NET Core stopping token reused
        // across machines) would otherwise hold this machine alive through the registration.
        _runCancel = cancellationToken.Register(() => Exit(new MachineExit(ExitKind.Stopped)));
        bool resume = _restoredFrom != null;
        if (_engine != null) _engine.Run();
        else if (_smp != null) _tasks.Start(_smp.Boot);
        else _tasks.Start(() => Entry(_kernel!, resume));
        // Mounts and host programs are put in place as soon as the guest is up.
        // (Not in an engine's process: they are its machine's.)
        if (Port is null && (_mounts.Length > 0 || _programs.Count > 0 || _config.Image is not null || _config.Network.Name is not null || resume)) _ = PrepareAsync(CancellationToken.None).ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        _gl?.StartForwarder();
        if (_config.DisplayVncPort is { } vnc) _ = Task.Run(() => GuestVnc.RunAsync(this, _display!, vnc));
        if (_det != null) StartDeterministic();
        // A deterministic guest takes no host timer's work (its interrupts would land at any time).
        else StartTrimTimer();
        return _exit.Task;
    }

    /// <summary>Queues a packet for the guest and raises the vsock interrupt; any thread may call it.</summary>
    private void DeliverVsock(byte[] pkt)
    {
        // A deterministic guest gets it at its next idle.
        if (Hold(HostChannel.Vsock, pkt)) return;
        if (_engine != null)
        {
            _engine.SendPacket(pkt);
            return;
        }
        ReleaseVsock(pkt);
    }

    private void ReleaseVsock(byte[] pkt)
    {
        lock (_toGuest) _toGuest.Enqueue(pkt);
        RaiseIrqs(1 << IrqVsock);
    }

    internal byte[]? PeekVsockPacket()
    {
        lock (_toGuest) return _toGuest.TryPeek(out var p) ? p : null;
    }

    internal byte[]? TakeVsockPacket()
    {
        lock (_toGuest) return _toGuest.TryDequeue(out var p) ? p : null;
    }

    /// <summary>Queues bytes for the guest's console input.</summary>
    public void Input(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || Hold(HostChannel.Stdin, data.ToArray())) return;
        if (_engine != null)
        {
            _engine.SendInput(data);
            return;
        }
        ReleaseInput(data);
    }

    private void ReleaseInput(ReadOnlySpan<byte> data)
    {
        lock (_inputLock)
        {
            foreach (byte b in data) _input.Enqueue(b);
        }
        WakeIdle();
    }

    internal int InputQueued
    {
        get { lock (_inputLock) return _input.Count; }
    }

    internal int ReadInput(Span<byte> dst)
    {
        lock (_inputLock)
        {
            int n = 0;
            while (n < dst.Length && _input.Count > 0) dst[n++] = _input.Dequeue();
            return n;
        }
    }

    internal void WakeIdle()
    {
        if (_detSmp != null)
        {
            _detSmp.Kick();
            return;
        }
        if (_smp != null)
        {
            _smp.WakeCpu0();
            return;
        }
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        Port?.Pump?.Wake();
    }

    /// <summary>Raises interrupt lines; the kernel sees them at its next entry into the host.</summary>
    internal void RaiseIrqs(int bits)
    {
        // A deterministic machine takes interrupts at its idle (MachineIdle).
        if (_smp != null && _detSmp == null)
        {
            // The SMP kernel takes its word atomically: the bits go there at once (as other CPUs'
            // interrupts for CPU 0 do), and CPU 0 is woken wherever it waits on it.
            Interlocked.Or(ref *(int*)(_memory.Base + _irqWord), bits);
            _smp.WakeCpu0();
            return;
        }
        Interlocked.Or(ref _pendingIrqs, bits);
        WakeIdle();
    }

    /// <summary>Writes pending interrupt bits into the kernel's interrupt word.</summary>
    internal void DeliverIrqs()
    {
        int bits = Interlocked.Exchange(ref _pendingIrqs, 0);
        if (bits == 0) return;
        int* word = (int*)(_memory.Base + _irqWord);
        *word |= bits;
    }

    internal void Exit(MachineExit exit)
    {
        if (_exit.TrySetResult(exit)) Shutdown();
    }

    internal void Fail(Exception e)
    {
        _fault = e;
        if (_exit.TrySetException(new InvalidOperationException("the kernel failed: " + e.Message, e))) Shutdown();
    }

    private void Shutdown()
    {
        _done.Cancel();
        Port?.Pump?.Wake();
        _runCancel.Dispose();
        _shm?.Stop();
        _detSmp?.Stop();
        if (_det != null) EndDeterministic();
        _trimTimer?.Dispose();
        // A kernel task leaves at its next entry into the host (CheckExited), or, in a loop that
        // never enters it (as a kernel whose memory a guest program corrupted might run), where
        // its code next passes a loop header: the kernel checks there for an interrupt, and the SMP
        // kernel takes its slices of steps there (both are translated with checks at loop headers).
        // go-linux's Kernel.Close does the same.
        _kernel?.Interrupt();
        _smp?.Interrupt();
        _p9Listener?.Dispose();
        foreach (var w in _shareWatches) w.Dispose();
        ClosePublished();
        _programListener?.Dispose();
        _gl?.Dispose();
        _va?.Dispose();
        _wayland?.Dispose();
        _vsock.Close();
        _net?.Close();
        _config.Network.Join?.Leave(this);
        WakeIdle();
        _engine?.Stop();
        _tasks?.DropAll();
        _smp?.DropAll();
    }

    public void Dispose()
    {
        Exit(new MachineExit(ExitKind.Stopped));
        if (_engine != null)
        {
            _engine.Dispose();
            foreach (var (_, disk) in _volumes) disk.Stream.Dispose();
            return;
        }
        // Every kernel thread leaves kernel code at its next entry into the host, or at the next
        // loop header its code passes (Shutdown). Only then can the memory go: a thread still in kernel code
        // would fault.
        if (_tasks.Join(TimeSpan.FromSeconds(5)) && (_smp?.Join(TimeSpan.FromSeconds(5)) ?? true))
        {
            _blocks?.Free();
            _hv?.Free();
            _smp?.FreeDirect();
            _direct?.Free();
            _smp?.FreeHv();
            _smp?.FreeBlocks();
            _memory.Dispose();
            // The volumes' files are the machine's own (other disks are the caller's).
            foreach (var (_, disk) in _volumes) disk.Stream.Dispose();
        }
    }
}
