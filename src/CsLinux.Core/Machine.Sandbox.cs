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
        string? no = c.Display is not null ? nameof(c.Display) : c.Sound ? nameof(c.Sound) : c.Shm ? nameof(c.Shm) : c.Wayland ? nameof(c.Wayland)
            : c.Gpu ? nameof(c.Gpu) : c.Hypervisor ? nameof(c.Hypervisor) : deterministic ? nameof(c.Deterministic) : null;
        if (no is not null) throw new ArgumentException($"MachineConfig.{no} does not work with MachineSandbox.Process");
        // It runs the guest's code in host processes, which the engine's process may not start.
        if (CsLinux.Jit.Direct.DirectCpu.Enabled) throw new ArgumentException("CSLINUX_DIRECT does not work with MachineSandbox.Process");
    }

    // ------------------------------------------------------------------ in the engine's process

    /// <summary>A machine that continues a snapshot whose ties the machine's process has checked.</summary>
    internal static Machine Resume(MachineSnapshot snapshot, MachineConfig config) => new(config, snapshot);

    internal bool HasNetwork => _net != null || Port is { HasNetwork: true };

    internal void EnginePacket(byte[] packet) => ReleaseVsock(packet);
    internal void EngineFrame(byte[] frame) => ReleaseFrames([frame]);

    internal void EngineSnapshot() => _ = AnswerAsync(LocalSnapshotAsync(_done.Token), trim: false, s =>
    {
        var at = new byte[8];
        foreach (var run in s.Pages)
            for (int done = 0; done < run.Data.Length; done += EngineWire.MemoryPiece)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(at, run.Offset + (ulong)done);
                Port!.Send(EngineWire.SnapshotMemory, at, run.Data.AsSpan(done, Math.Min(EngineWire.MemoryPiece, run.Data.Length - done)));
            }
        Port!.Send(EngineWire.Message(EngineWire.SnapshotDone, w =>
        {
            w.Write(s.MonotonicNs);
            EngineWire.Write(w, s.Balloon);
        }));
    });

    internal void EngineTrim() => _ = AnswerAsync(LocalTrimAsync(_done.Token), trim: true, t => Port!.Send(EngineWire.Message(EngineWire.TrimDone, w =>
    {
        w.Write(t.FreeBytes);
        w.Write(t.DiscardedBytes);
    })));

    private async Task AnswerAsync<T>(Task<T> work, bool trim, Action<T> answer)
    {
        try
        {
            answer(await work.ConfigureAwait(false));
        }
        catch (Exception e)
        {
            Port!.Send(EngineWire.Message(EngineWire.SnapshotFailed, w =>
            {
                w.Write(e is SnapshotBlockedException);
                w.Write(e.Message);
                w.Write(trim);
            }));
        }
    }
}
