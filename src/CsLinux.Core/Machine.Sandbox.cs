using System.Buffers.Binary;
using CsLinux.Sandbox;

namespace CsLinux;

/// <summary>Where a machine's engine (its kernel, its CPUs and its memory) runs: <see cref="MachineConfig.Sandbox"/>.</summary>
public enum MachineSandbox
{
    /// <summary>In this process. The translated kernel's memory checks and the block JIT's code checker are what keeps the guest in.</summary>
    None,

    /// <summary>
    /// In a process of its own that can reach nothing but this one (Linux on x64 and arm64): Landlock
    /// denies it files and the network, and a seccomp filter leaves it only the system calls that
    /// memory, threads and clocks take. A guest that breaks out of the engine is then still in a
    /// process that can open no file, make no connection and start no program. Shared directories,
    /// network rules, host programs and disks' files stay in this process.
    /// </summary>
    Process,
}

/// <summary>A machine's engine process could not be made, or ended on its own. A machine that asks for <see cref="MachineSandbox.Process"/> never runs without it.</summary>
public sealed class SandboxException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

public sealed partial class Machine
{
    /// <summary>The engine's process, on a machine with <see cref="MachineSandbox.Process"/>: this process then has no kernel, memory or CPU of the machine's.</summary>
    private readonly EngineProcess? _engine;

    /// <summary>In an engine's process: the way to the process that has the machine's devices.</summary>
    private EnginePort? Port => _config.EnginePort;

    /// <summary>The process id of the machine's engine, or null when it runs in this process.</summary>
    public int? EngineProcessId => _engine?.ProcessId;

    internal EngineProcess? Engine => _engine;

    /// <summary>The guest memory of a machine whose engine is a process: the size this side gave it.</summary>
    internal ulong SandboxMemoryBytes { get; }

    /// <summary>Reports what an engine process cannot carry yet: the devices whose host side works in the guest's memory, and the modes tied to this process.</summary>
    private static void CheckSandbox(MachineConfig c, bool deterministic)
    {
        EngineProcess.CheckPlatform();
        if (SandboxConflict(c, deterministic) is { } no) throw new ArgumentException($"{(no.StartsWith("CSLINUX_", StringComparison.Ordinal) ? no : "MachineConfig." + no)} does not work with MachineSandbox.Process");
    }

    /// <summary>What of a machine's configuration keeps its engine in this process: a property's name, or a variable's of the environment. Null: nothing.</summary>
    internal static string? SandboxConflict(MachineConfig c, bool deterministic)
        => c.Display is not null ? nameof(c.Display) : c.Sound ? nameof(c.Sound) : c.Shm ? nameof(c.Shm) : c.Wayland ? nameof(c.Wayland)
            : c.Gpu ? nameof(c.Gpu) : c.Hypervisor ? nameof(c.Hypervisor) : deterministic ? nameof(c.Deterministic)
            // It runs the guest's code in host processes, which the engine's process may not start.
            : CsLinux.Jit.Direct.DirectCpu.Enabled ? "CSLINUX_DIRECT" : null;

    /// <summary>As the constructor decides it.</summary>
    internal static bool IsDeterministic(MachineConfig c) => c.Deterministic || Environment.GetEnvironmentVariable("CSLINUX_DETERMINISTIC") == "1";

    // ------------------------------------------------------------------ in the engine's process

    /// <summary>A machine that continues a snapshot whose ties the machine's process has checked.</summary>
    internal static Machine Resume(MachineSnapshot snapshot, MachineConfig config) => new(config, snapshot);

    internal bool HasNetwork => _net != null || Port is { HasNetwork: true };

    /// <summary>In an engine: whether the kernel idles while another thread reads what the machine's process sends.</summary>
    internal volatile bool IdleBlocked;

    private Func<uint>? _idleChanges;
    private MessagePump.Handler? _idleTake;

    /// <summary>In an engine: takes a message that only queues something for the guest; false for any other.</summary>
    internal bool EngineTake(uint op, ReadOnlySpan<byte> body)
    {
        switch (op)
        {
            case EngineWire.Packet: ReleaseVsock(body.ToArray()); return true;
            case EngineWire.Frame: ReleaseFrames([body.ToArray()]); return true;
            case EngineWire.Input: Input(body); return true;
            default: return false;
        }
    }

    /// <summary>The idle of an engine's kernel: it reads what the machine's process sends itself, unless another thread does now (false).</summary>
    private bool IdleOnPump(MessagePump pump, long waitNs)
    {
        _idleChanges ??= () => _wake.CurrentCount > 0 || _done.IsCancellationRequested ? 1u : 0;
        if (!pump.WaitFor(_idleChanges, 0, _idleTake ??= EngineTake, waitNs)) return false;
        _wake.Wait(0);
        _done.Token.ThrowIfCancellationRequested();
        return true;
    }

    /// <summary>In an engine: takes a snapshot and sends it. Every reply starts with the request's <paramref name="number"/>: the machine's process may have given it up, and asked again.</summary>
    internal void EngineSnapshot(ulong number) => _ = AnswerAsync(LocalSnapshotAsync(_done.Token), number, s =>
    {
        var at = new byte[EngineWire.PieceBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(at, number);
        foreach (var run in s.Pages)
            for (int done = 0; done < run.Data.Length; done += EngineWire.MemoryPiece)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(at.AsSpan(EngineWire.NumberBytes), run.Offset + (ulong)done);
                Port!.Send(EngineWire.SnapshotMemory, at, run.Data.AsSpan(done, Math.Min(EngineWire.MemoryPiece, run.Data.Length - done)));
            }
        Port!.Send(EngineWire.Message(EngineWire.SnapshotDone, w =>
        {
            w.Write(number);
            w.Write(s.MonotonicNs);
            EngineWire.Write(w, s.Balloon);
        }));
    });

    internal void EngineTrim(ulong number)
    {
        // The machine's process asks for one thing at a time: a snapshot still waiting was given up, and must not take the trim's cycle.
        Volatile.Write(ref _snapshotRequest, null);
        _ = AnswerAsync(LocalTrimAsync(_done.Token), number, t => Port!.Send(EngineWire.Message(EngineWire.TrimDone, w =>
        {
            w.Write(number);
            w.Write(t.FreeBytes);
            w.Write(t.DiscardedBytes);
        })));
    }

    private async Task AnswerAsync<T>(Task<T> work, ulong number, Action<T> answer)
    {
        try
        {
            answer(await work.ConfigureAwait(false));
        }
        catch (Exception e)
        {
            Port!.Send(EngineWire.Message(EngineWire.SnapshotFailed, w =>
            {
                w.Write(number);
                w.Write(e is SnapshotBlockedException);
                w.Write(e.Message);
            }));
        }
    }
}
