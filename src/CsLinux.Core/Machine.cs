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
    /// <summary>Pages of memory the kernel image declares.</summary>
    private const ulong KernelImagePages = 174;

    private readonly MachineConfig _config;
    private readonly LinearMemory _memory;
    private readonly KernelModule _kernel;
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
    private readonly Jit.JitHost _jit;
    private readonly CsLinux.Jit.Block.BlockCpu? _blocks;
    private int _pendingIrqs;
    private readonly GuestDisplay? _display;
    private readonly GuestSound? _sound;
    private readonly CsLinux.Virtio.VirtioHost? _virtio;
    private readonly CsLinux.Viewer.GlRelay? _gl;
    private readonly CsLinux.Viewer.PageVsock? _va;
    private readonly CsLinux.Viewer.PageGpuLink? _gpuLink;
    private Exception? _fault;

    public Machine(MachineConfig? config = null) : this(config ?? new MachineConfig(), null)
    {
    }

    private Machine(MachineConfig config, MachineSnapshot? snapshot)
    {
        _config = config;
        _restoredFrom = snapshot;
        ulong pages = ((snapshot?.MemoryBytes ?? _config.MemoryBytes) + PageSize - 1) / PageSize;
        if (pages < KernelImagePages) throw new ArgumentException($"MemoryBytes is below the kernel image size ({KernelImagePages * PageSize} bytes)");
        if (pages > 65536) throw new ArgumentException("MemoryBytes is above 4 GiB");
        // An image is the first disk (/dev/wda), before the configured ones.
        _disks = _config.Image is { } image ? [new Disk(image.OpenFileSystem(), readOnly: true), .. _config.Disks] : [.. _config.Disks];
        if (_disks.Count > 16) throw new ArgumentException("the kernel takes at most 16 disks, an image's included");
        ResolveMounts();
        ResolvePrograms();

        // The kernel imports its memory: the host decides its size, and the kernel sizes its RAM
        // from memory.size at boot. The reservation is the configured size, so the kernel cannot
        // grow it further, followed by the guard region the unchecked translation relies on.
        _memory = new LinearMemory(KernelImagePages, 65536, reservePages: pages, guarded: true);
        _vsock = new VsockHost(DeliverVsock);
        StartNetwork();
        _display = _config.Display is { } size ? new GuestDisplay(this, size) : null;
        _sound = _config.Sound ? new GuestSound(this) : null;
        if (_config.Gpu)
        {
            if (_display is null) throw new ArgumentException("MachineConfig.Gpu needs a Display");
            _virtio = new CsLinux.Virtio.VirtioHost(new CsLinux.Virtio.LinearMemoryView(_memory), () => RaiseIrqs(1 << CsLinux.Virtio.VirtioHost.Irq));
            // With Gl, 3D too: virglrenderer in the viewer page renders and presents.
            if (_config.Gl) _gpuLink = new CsLinux.Viewer.PageGpuLink();
            var gpu = new CsLinux.Virtio.VirtioGpu(_virtio.Memory, _display, _gpuLink is null ? null : new CsLinux.Virtio.VirglBackend(_gpuLink, _virtio.Memory));
            gpu.ConfigChanged = () => _virtio.ConfigChanged(gpu);
            _virtio.Add(gpu);
        }
        if (_config.Gl)
        {
            if (_display is null) throw new ArgumentException("MachineConfig.Gl needs a Display");
            _gl = new CsLinux.Viewer.GlRelay(this);
        }
        if (_config.Va)
        {
            if (_virtio is null) throw new ArgumentException("MachineConfig.Va needs Gpu");
            _va = new CsLinux.Viewer.PageVsock(this, CsLinux.Viewer.PageVsock.VaPort);
        }
        _host = new Host(this, _config);
        _jit = new Jit.JitHost(this, _config.Jit == GuestJit.Region);
        _tasks = new Tasks(this);
        _kernel = new KernelModule(new KernelModule.Imports
        {
            Unkernel = _host,
            WasiSnapshotPreview1 = _host,
            Env_Memory = _memory,
        });
        if (_memory.Grow(pages - KernelImagePages) < 0)
            throw new OutOfMemoryException($"cannot give the guest {pages * PageSize} bytes of memory");
        if (_config.Jit == GuestJit.BasicBlock) _blocks = CsLinux.Jit.Block.BlockCpu.Install(this);
        if (snapshot != null) ApplySnapshot(snapshot);
    }

    /// <summary>Host interrupt lines: bits of the kernel's wasm_host_irqs word.</summary>
    private const int IrqVsock = 6;

    internal LinearMemory Memory => _memory;

    /// <summary>The guest's display and input devices; null without <see cref="MachineConfig.Display"/>.</summary>
    public GuestDisplay? Display => _display;

    /// <summary>The guest's sound card; null without <see cref="MachineConfig.Sound"/>.</summary>
    public GuestSound? Sound => _sound;

    internal CsLinux.Virtio.VirtioHost? Virtio => _virtio;
    internal CsLinux.Viewer.GlRelay? Gl => _gl;
    internal CsLinux.Viewer.PageVsock? Va => _va;
    internal CsLinux.Viewer.PageGpuLink? GpuLink => _gpuLink;
    internal Jit.JitHost Jit => _jit;

    /// <summary>What the guest CPU's JIT has done (<see cref="MachineConfig.Jit"/>).</summary>
    public GuestJitStats JitStats => _config.Jit == GuestJit.BasicBlock
        ? _blocks?.Stats(true) ?? new GuestJitStats(false, 0, 0, 0, 0, 0, TimeSpan.Zero)
        : _jit.Stats;
    internal IReadOnlyList<Disk> Disks => _disks;
    internal VsockHost Vsock => _vsock;
    internal Tasks Tasks => _tasks;
    internal KernelModule Kernel => _kernel;
    internal SemaphoreSlim Wake => _wake;
    internal CancellationToken Done => _done.Token;
    public bool Exited => _done.IsCancellationRequested;

    /// <summary>Nanoseconds since the machine was made: the kernel's monotonic clock.</summary>
    internal ulong MonotonicNs => _clockOffsetNs + (ulong)(_clock.ElapsedTicks * (1_000_000_000.0 / Stopwatch.Frequency));

    /// <summary>Boots the kernel and completes when it powers off, panics or is stopped.</summary>
    public Task<MachineExit> RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("a machine runs once");
        cancellationToken.Register(() => Exit(new MachineExit(ExitKind.Stopped)));
        bool resume = _restoredFrom != null;
        _tasks.Start(() => Entry(_kernel, resume));
        // Mounts and host programs are put in place as soon as the guest is up.
        if (_mounts.Length > 0 || _programs.Count > 0 || _config.Image is not null || _config.Network.Name is not null || resume) _ = PrepareAsync(CancellationToken.None).ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        _gl?.StartForwarder();
        return _exit.Task;
    }

    /// <summary>Queues a packet for the guest and raises the vsock interrupt; any thread may call it.</summary>
    private void DeliverVsock(byte[] pkt)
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
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    /// <summary>Raises interrupt lines; the kernel sees them at its next entry into the host.</summary>
    internal void RaiseIrqs(int bits)
    {
        Interlocked.Or(ref _pendingIrqs, bits);
        WakeIdle();
    }

    /// <summary>Writes pending interrupt bits into the kernel's interrupt word.</summary>
    internal void DeliverIrqs()
    {
        int bits = Interlocked.Exchange(ref _pendingIrqs, 0);
        if (bits == 0) return;
        int* word = (int*)(_memory.Base + (uint)_kernel.wasm_host_irqs);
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
        // A kernel task leaves at its next entry into the host (CheckExited), or, in a loop that
        // never enters it (as a kernel whose memory a guest program corrupted might run), where
        // its code next takes a slice of steps: within 65536 (the kernel is translated with a step
        // budget). go-linux's Kernel.Close does the same.
        _kernel.Interrupt();
        _p9Listener?.Dispose();
        _programListener?.Dispose();
        _gl?.Dispose();
        _va?.Dispose();
        _vsock.Close();
        _net?.Close();
        _config.Network.Join?.Leave(this);
        WakeIdle();
        _tasks.DropAll();
    }

    public void Dispose()
    {
        Exit(new MachineExit(ExitKind.Stopped));
        // Every kernel thread leaves kernel code at its next entry into the host, or within 65536
        // steps of its code (Shutdown). Only then can the memory go: a thread still in kernel code
        // would fault.
        if (_tasks.Join(TimeSpan.FromSeconds(5)))
        {
            _blocks?.Free();
            _memory.Dispose();
        }
    }
}
