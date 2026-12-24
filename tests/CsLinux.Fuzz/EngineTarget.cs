using System.Buffers.Binary;
using CsLinux.Sandbox;

namespace CsLinux.Fuzz;

/// <summary>
/// What an engine process sends its machine (MachineSandbox.Process): the messages a guest that had
/// taken the engine over could send. The input is messages, each an index into the operations, a
/// u16 length and the body. The machine has a share, a disk, a host program and a network that
/// permits nothing, so packets and frames get to what serves them. A message is refused or taken;
/// the machine may end of it, this process may not.
/// </summary>
internal sealed class EngineTarget : ITarget
{
    public string Name => "engine";
    public string Description => "messages and disk requests of an engine process (EngineProcess.Take)";

    private static readonly uint[] s_ops =
    [
        EngineWire.GuestPacket, EngineWire.GuestFrame, EngineWire.Console, EngineWire.GuestReady, EngineWire.Ready, EngineWire.Failed, EngineWire.Exit, EngineWire.Fault,
        EngineWire.SnapshotMemory, EngineWire.SnapshotDone, EngineWire.SnapshotFailed, EngineWire.TrimDone, EngineWire.StatsReply, AskSnapshot, AskTrim, Disk, 0, 1000,
    ];
    private const uint AskSnapshot = 200, AskTrim = 201, Disk = 202;

    private static Machine? s_machine;

    private static Machine Shared()
    {
        if (s_machine is { Exited: false } vm) return vm;
        s_machine?.Dispose();
        var config = new MachineConfig { Sandbox = MachineSandbox.Process, Console = Stream.Null, MemoryBytes = 128 << 20 };
        config.Mounts.Add(new Mount(Targets.TempDir("engine"), "/s"));
        config.Disks.Add(new Disk(new MemoryStream(new byte[1 << 20])));
        config.Programs.Add(new HostProgram("/usr/bin/hostprog", static (_, _) => Task.FromResult(0)));
        config.Network.Permit = static (_, _) => ValueTask.FromResult(false);
        s_machine = new Machine(config);
        _ = s_machine.RunAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        return s_machine;
    }

    private static byte[] Message(uint op, params byte[] body)
    {
        var m = new byte[3 + body.Length];
        m[0] = (byte)Array.IndexOf(s_ops, op);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1), (ushort)body.Length);
        body.CopyTo(m, 3);
        return m;
    }

    private static byte[] Body(Action<BinaryWriter> write)
    {
        var ms = new MemoryStream();
        write(new BinaryWriter(ms));
        return ms.ToArray();
    }

    private static byte[] Packet(uint src, uint dst, ushort op, params byte[] payload) => Message(EngineWire.GuestPacket, VsockHost.Encode(new VsockHost.Header
    {
        SrcCid = 3, DstCid = VsockHost.HostCid, SrcPort = src, DstPort = dst, Type = VsockHost.TypeStream, Op = op, BufAlloc = 1 << 18,
    }, payload));

    public IEnumerable<byte[]> Seeds()
    {
        // The file server's port and the host programs'.
        foreach (uint port in new uint[] { 564, 1019 })
            yield return [.. Packet(50000, port, VsockHost.OpRequest), .. Packet(50000, port, VsockHost.OpReadWrite, 19, 0, 0, 0, 100, 255, 255, 0, 32, 0, 0, 8, 0, (byte)'9', (byte)'P', (byte)'2', (byte)'0'), .. Packet(50000, port, VsockHost.OpReset)];
        // ARP for the gateway, a UDP datagram to its DNS server, a TCP SYN.
        byte[] eth = [0x52, 0x55, 10, 0, 2, 2, 0x52, 0x54, 0, 0x12, 0x34, 0x56];
        byte[] ip = [0x45, 0, 0, 44, 0, 1, 0, 0, 64, 17, 0, 0, 10, 0, 2, 15, 10, 0, 2, 3];
        yield return [
            .. Message(EngineWire.GuestFrame, [.. eth, 8, 6, 0, 1, 8, 0, 6, 4, 0, 1, .. eth[6..], 10, 0, 2, 15, 0, 0, 0, 0, 0, 0, 10, 0, 2, 2]),
            .. Message(EngineWire.GuestFrame, [.. eth, 8, 0, .. ip, 0xc0, 0, 0, 53, 0, 24, 0, 0, 0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0]),
            .. Message(EngineWire.GuestFrame, [.. eth, 8, 0, .. ip[..9], 6, .. ip[10..], 0xc0, 1, 0, 80, 0, 0, 0, 1, 0, 0, 0, 0, 0x50, 2, 0xff, 0xff, 0, 0, 0, 0]),
        ];
        var page = new byte[EngineWire.PieceBytes + 4096];
        page[9] = 16;
        yield return [
            .. Message(EngineWire.Console, "text\x1b[2J"u8.ToArray()),
            .. Message(EngineWire.GuestReady, Body(w => { w.Write(3UL); w.Write(65580); })),
            .. Message(AskSnapshot),
            .. Message(EngineWire.SnapshotMemory, page),
            .. Message(EngineWire.SnapshotDone, Body(w => { w.Write(0UL); w.Write(5UL); w.Write(true); w.Write(0); w.Write(15); w.Write(1UL << 32); w.Write(0u); w.Write(1); w.Write(0); w.Write(64); w.Write(4096UL); w.Write(8192UL); w.Write(12288UL); w.Write((ushort)0); })),
            .. Message(AskTrim),
            .. Message(EngineWire.TrimDone, Body(w => { w.Write(0UL); w.Write(1L); w.Write(2L); })),
            .. Message(AskSnapshot),
            .. Message(EngineWire.SnapshotFailed, Body(w => { w.Write(0UL); w.Write(true); w.Write("a task"); })),
            .. Message(EngineWire.StatsReply, Body(w => { EngineWire.Write(w, new GuestJitStats(true, 1, 2, 3, 4, 5, TimeSpan.Zero)); w.Write(1L); w.Write(2L); w.Write(3L); })),
            .. Message(Disk, Body(w => { w.Write(EngineWire.DiskRead); w.Write(0); w.Write(4096UL); w.Write(512); })),
            .. Message(Disk, Body(w => { w.Write(EngineWire.DiskWrite); w.Write(0); w.Write((1UL << 20) - 512); w.Write(512); })),
        ];
        yield return [.. Message(EngineWire.Ready), .. Message(EngineWire.Failed, Body(w => { w.Write(1); w.Write("no"); })), .. Message(1000), .. Message(0)];
        yield return Message(EngineWire.Fault, Body(w => w.Write("a fault")));
        yield return Message(EngineWire.Exit, Body(w => { w.Write(1); w.Write(253); w.Write(true); w.Write("panic"); EngineWire.Write(w, default(GuestJitStats)); w.Write(1L); w.Write(2L); w.Write(3L); }));
    }

    public void Run(byte[] input)
    {
        if (!OperatingSystem.IsLinux()) return;
        var vm = Shared();
        var engine = vm.Engine!;
        for (int at = 0; at + 3 <= input.Length;)
        {
            uint op = s_ops[input[at] % s_ops.Length];
            int length = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(at + 1)), input.Length - at - 3);
            var body = input.AsSpan(at + 3, length);
            at += 3 + length;
            switch (op)
            {
                case AskSnapshot: Forget(engine.SnapshotAsync()); break;
                case AskTrim: Forget(engine.TrimAsync()); break;
                case Disk:
                    if (body.Length < 20) break;
                    engine.DiskRequest(BinaryPrimitives.ReadUInt32LittleEndian(body), BinaryPrimitives.ReadUInt32LittleEndian(body[4..]), BinaryPrimitives.ReadUInt64LittleEndian(body[8..]),
                        new byte[BinaryPrimitives.ReadUInt32LittleEndian(body[16..]) % (EngineWire.MaxDiskTransfer + 1)]);
                    break;
                case EngineWire.SnapshotMemory or EngineWire.SnapshotDone or EngineWire.SnapshotFailed or EngineWire.TrimDone when body.Length >= EngineWire.NumberBytes:
                    // The number counts back from the last request's: the machine is every input's.
                    var reply = body.ToArray();
                    BinaryPrimitives.WriteUInt64LittleEndian(reply, engine.LastNumber - BinaryPrimitives.ReadUInt64LittleEndian(reply));
                    engine.Take(op, reply);
                    break;
                default: engine.Take(op, body); break;
            }
        }
        // It still answers, unless the messages ended it.
        if (!vm.Exited) _ = vm.JitStats;
    }

    private static void Forget(Task t) => t.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
}
