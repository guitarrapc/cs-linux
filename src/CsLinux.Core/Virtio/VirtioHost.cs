using System.Buffers.Binary;

namespace CsLinux.Virtio;

/// <summary>One buffer of a descriptor chain: kernel memory at <see cref="Addr"/>, <see cref="Len"/> bytes.</summary>
internal readonly record struct VirtqBuffer(ulong Addr, uint Len);

/// <summary>A descriptor chain the driver made available: what the device reads, then what it writes.</summary>
internal sealed class VirtqChain(ushort head)
{
    public ushort Head { get; } = head;
    public List<VirtqBuffer> Readable { get; } = [];
    public List<VirtqBuffer> Writable { get; } = [];
}

/// <summary>A device model behind the transport (unkernel's VirtioDeviceModel).</summary>
internal interface IVirtioDevice
{
    /// <summary>Virtio device ID (16: GPU).</summary>
    int DeviceId { get; }
    /// <summary>Device feature bits (VIRTIO_F_VERSION_1 is added by the transport).</summary>
    ulong Features { get; }
    /// <summary>The largest size of each queue; the queue count is the length.</summary>
    int[] QueueSizes { get; }
    /// <summary>The config space, little endian.</summary>
    byte[] Config();
    void ConfigWrite(int offset, ReadOnlySpan<byte> data);
    /// <summary>The driver reset the device: forget everything it told.</summary>
    void Reset();
    /// <summary>Queue <paramref name="q"/> has new available chains (on the kernel's thread).</summary>
    void Notify(Virtqueue q);
}

/// <summary>
/// A split virtqueue in the kernel's memory (unkernel's js/core/virtio.ts). Every address in a
/// ring or a command is an offset into the kernel's memory (the kernel runs in its direct map).
/// </summary>
internal sealed unsafe class Virtqueue
{
    private const ushort DescNext = 1, DescWrite = 2, DescIndirect = 4, AvailNoInterrupt = 1;
    private readonly LinearMemoryView _mem;
    private readonly Action<Virtqueue> _pushed;

    public Virtqueue(int index, int num, ulong desc, ulong avail, ulong used, LinearMemoryView mem, Action<Virtqueue> pushed)
    {
        Index = index;
        Num = num;
        Desc = desc;
        Avail = avail;
        Used = used;
        _mem = mem;
        _pushed = pushed;
    }

    public int Index { get; }
    public int Num { get; }
    public ulong Desc { get; }
    public ulong Avail { get; }
    public ulong Used { get; }
    /// <summary>The next available-ring slot the device has not taken.</summary>
    public ushort LastAvail { get; internal set; }
    /// <summary>False once the driver reset the device or took the queue down: pop and push do nothing.</summary>
    public bool Alive { get; set; } = true;

    private ushort U16(ulong at) => Volatile.Read(ref *(ushort*)(_mem.Base + at));

    private ushort AvailIdx => U16(Avail + 2);

    public int Pending => (ushort)(AvailIdx - LastAvail);

    public bool NoInterrupt => (U16(Avail) & AvailNoInterrupt) != 0;

    /// <summary>Takes the next available chain, or null; throws on a malformed one.</summary>
    public VirtqChain? Pop()
    {
        if (!Alive || Pending == 0) return null;
        // A driver never makes more chains available than the queue holds (virtio 1.x, 2.7.13):
        // an index past that is a broken driver, and taking 65,535 chains for it is work for nothing.
        if (Pending > Num) throw new InvalidDataException($"queue {Index}: {Pending} chains available in a queue of {Num}");
        ushort head = U16(Avail + 4 + 2 * (ulong)(LastAvail % Num));
        LastAvail++;
        if (head >= Num) throw new InvalidDataException($"queue {Index}: head {head} out of range");
        var chain = new VirtqChain(head);
        int i = head;
        for (int n = 0; ; n++)
        {
            if (n >= Num) throw new InvalidDataException($"queue {Index}: descriptor loop at {head}");
            byte* d = _mem.Base + Desc + 16 * (ulong)i;
            ulong addr = *(ulong*)d;
            uint len = *(uint*)(d + 8);
            ushort flags = *(ushort*)(d + 12);
            ushort next = *(ushort*)(d + 14);
            if ((flags & DescIndirect) != 0) throw new InvalidDataException($"queue {Index}: indirect descriptor (not negotiated)");
            if (!_mem.InRange(addr, len)) throw new InvalidDataException($"queue {Index}: buffer 0x{addr:x}+{len} outside memory");
            if ((flags & DescWrite) != 0)
            {
                // Nor may the device write the available ring: a buffer over its index would make
                // chains available as the device fills it, and a device taking them never ends.
                if (addr < Avail + 6 + 2 * (ulong)Num && Avail < addr + len) throw new InvalidDataException($"queue {Index}: writable buffer 0x{addr:x}+{len} over the available ring");
                chain.Writable.Add(new VirtqBuffer(addr, len));
            }
            else
            {
                if (chain.Writable.Count > 0) throw new InvalidDataException($"queue {Index}: readable descriptor after a writable one");
                chain.Readable.Add(new VirtqBuffer(addr, len));
            }
            if ((flags & DescNext) == 0) break;
            if (next >= Num) throw new InvalidDataException($"queue {Index}: next {next} out of range");
            i = next;
        }
        return chain;
    }

    /// <summary>A copy of the chain's readable bytes (at most <paramref name="max"/>).</summary>
    public byte[] Read(VirtqChain chain, int max = int.MaxValue)
    {
        long total = 0;
        foreach (var b in chain.Readable) total += b.Len;
        var o = new byte[(int)Math.Min(total, max)];
        int off = 0;
        foreach (var b in chain.Readable)
        {
            if (off >= o.Length) break;
            int n = (int)Math.Min(b.Len, (uint)(o.Length - off));
            new ReadOnlySpan<byte>(_mem.Base + b.Addr, n).CopyTo(o.AsSpan(off));
            off += n;
        }
        return o;
    }

    /// <summary>Writes <paramref name="data"/> into the chain's writable buffers; returns the bytes written.</summary>
    public int Write(VirtqChain chain, ReadOnlySpan<byte> data)
    {
        int off = 0;
        foreach (var b in chain.Writable)
        {
            if (off >= data.Length) break;
            int n = (int)Math.Min(b.Len, (uint)(data.Length - off));
            data.Slice(off, n).CopyTo(new Span<byte>(_mem.Base + b.Addr, n));
            off += n;
        }
        return off;
    }

    /// <summary>Returns the chain to the driver with <paramref name="len"/> bytes written, and tells the transport.</summary>
    public void Push(VirtqChain chain, int len)
    {
        if (!Alive) return;
        ushort idx = U16(Used + 2);
        byte* e = _mem.Base + Used + 4 + 8 * (ulong)(idx % Num);
        *(uint*)e = chain.Head;
        *(uint*)(e + 4) = (uint)len;
        // The element before the index (a release store).
        Volatile.Write(ref *(ushort*)(_mem.Base + Used + 2), (ushort)(idx + 1));
        _pushed(this);
    }
}

/// <summary>A virtqueue as a snapshot keeps it.</summary>
internal sealed record VirtqState(int Index, int Num, ulong Desc, ulong Avail, ulong Used, ushort LastAvail);

/// <summary>A device's transport state as a snapshot keeps it (<see cref="VirtioHost.Save"/>).</summary>
internal sealed record VirtioDeviceState(int Device, int Status, ulong Features, VirtqState[] Queues);

/// <summary>The kernel's memory as the virtio host reads it.</summary>
internal sealed unsafe class LinearMemoryView(Wasm2Cs.Runtime.LinearMemory memory)
{
    public byte* Base => memory.Base;
    public ulong Size => memory.Size;
    public bool InRange(ulong addr, ulong len) => addr <= Size && len <= Size - addr;
}

/// <summary>
/// The host side of unkernel's kwvirtio: a virtio transport whose registers are host imports,
/// with split virtqueues the host reads and writes in kernel memory (js/core/virtio.ts).
/// Devices are numbered in the order given. Features: VIRTIO_F_VERSION_1 and the model's; no
/// indirect descriptors, no event index, no packed rings.
/// </summary>
internal sealed class VirtioHost(LinearMemoryView memory, Action raise)
{
    public const int Irq = 10;
    private const ulong FVersion1 = 1UL << 32;
    private const int StatusDriverOk = 4, StatusNeedsReset = 0x40;
    private const int IntVring = 1, IntConfig = 2;

    private sealed class Slot(IVirtioDevice model)
    {
        public IVirtioDevice Model { get; } = model;
        public int Status;
        public ulong Features;
        public int Isr;
        public Virtqueue?[] Queues = [];
    }

    private readonly List<Slot> _devices = [];

    public LinearMemoryView Memory => memory;

    public void Add(IVirtioDevice model) => _devices.Add(new Slot(model));

    /// <summary>The model's device number (the order it was added in), or -1.</summary>
    public int IndexOf(IVirtioDevice model) => _devices.FindIndex(s => s.Model == model);

    /// <summary>The transport's state of a device, for a snapshot: its status, features and queues.</summary>
    public VirtioDeviceState Save(IVirtioDevice model)
    {
        var d = _devices.Find(s => s.Model == model) ?? throw new ArgumentException("not a device of this host", nameof(model));
        var queues = d.Queues.Where(q => q is { Alive: true })
            .Select(q => new VirtqState(q!.Index, q.Num, q.Desc, q.Avail, q.Used, q.LastAvail)).ToArray();
        return new VirtioDeviceState(IndexOf(model), d.Status, d.Features, queues);
    }

    /// <summary>Puts a snapshot's transport state of a device back (the kernel's driver resumes with its queues where they were).</summary>
    public void Restore(IVirtioDevice model, VirtioDeviceState state)
    {
        var d = _devices.Find(s => s.Model == model) ?? throw new ArgumentException("not a device of this host", nameof(model));
        if (state.Device != IndexOf(model)) throw new InvalidDataException($"the snapshot's virtio device {state.Device} is device {IndexOf(model)} here");
        if (((state.Features) & ~(model.Features | FVersion1)) != 0) throw new InvalidDataException("the snapshot's virtio device has features this one does not offer");
        DropQueues(d);
        d.Status = state.Status & 0xff;
        d.Features = state.Features;
        d.Isr = 0;
        d.Queues = new Virtqueue?[model.QueueSizes.Length];
        foreach (var q in state.Queues)
        {
            if (QueueSet(IndexOf(model), q.Index, q.Num, (long)q.Desc, (long)q.Avail, (long)q.Used) != 0 || d.Queues[q.Index] is not { } vq)
                throw new InvalidDataException($"the snapshot's virtio queue {q.Index} does not fit this machine");
            vq.LastAvail = q.LastAvail;
        }
    }

    /// <summary>The model's configuration changed: tells the driver (a config interrupt).</summary>
    public void ConfigChanged(IVirtioDevice model)
    {
        var d = _devices.Find(s => s.Model == model);
        if (d == null || (d.Status & StatusDriverOk) == 0) return;
        Interlocked.Or(ref d.Isr, IntConfig);
        raise();
    }

    private Slot? At(int dev) => (uint)dev < (uint)_devices.Count ? _devices[dev] : null;

    private static void DropQueues(Slot d)
    {
        foreach (var q in d.Queues) if (q != null) q.Alive = false;
        d.Queues = [];
    }

    private void Pushed(Slot d, Virtqueue q)
    {
        if (q.NoInterrupt) return;
        Interlocked.Or(ref d.Isr, IntVring);
        raise();
    }

    public int Init(int index) => At(index)?.Model.DeviceId ?? 0;

    public long DeviceFeatures(int dev) => At(dev) is { } d ? (long)(d.Model.Features | FVersion1) : 0;

    public int SetFeatures(int dev, long features)
    {
        if (At(dev) is not { } d) return -19;
        ulong offered = d.Model.Features | FVersion1;
        if (((ulong)features & ~offered) != 0) return -22;
        d.Features = (ulong)features;
        return 0;
    }

    public unsafe void Config(int dev, int offset, long buf, int len, bool write)
    {
        if (At(dev) is not { } d || len <= 0 || !memory.InRange((ulong)buf, (ulong)len)) return;
        var at = new Span<byte>(memory.Base + buf, len);
        if (write)
        {
            d.Model.ConfigWrite(offset, at);
            return;
        }
        at.Clear();
        var cfg = d.Model.Config();
        if ((uint)offset < (uint)cfg.Length) cfg.AsSpan(offset, Math.Min(len, cfg.Length - offset)).CopyTo(at);
    }

    public void SetStatus(int dev, int status)
    {
        if (At(dev) is not { } d) return;
        status &= 0xff;
        if (status == 0)
        {
            d.Status = 0;
            d.Features = 0;
            d.Isr = 0;
            DropQueues(d);
            d.Model.Reset();
            return;
        }
        d.Status = status;
    }

    public int QueueMax(int dev, int index) => At(dev) is { } d && (uint)index < (uint)d.Model.QueueSizes.Length ? d.Model.QueueSizes[index] : 0;

    public int QueueSet(int dev, int index, int num, long desc, long avail, long used)
    {
        if (At(dev) is not { } d || (uint)index >= (uint)d.Model.QueueSizes.Length) return -2;
        if (d.Queues.Length < d.Model.QueueSizes.Length) Array.Resize(ref d.Queues, d.Model.QueueSizes.Length);
        if (d.Queues[index] is { } old) old.Alive = false;
        if (num == 0)
        {
            d.Queues[index] = null;
            return 0;
        }
        if (num < 0 || num > d.Model.QueueSizes[index] || (num & (num - 1)) != 0) return -22;
        if (!memory.InRange((ulong)desc, 16UL * (ulong)num) || !memory.InRange((ulong)avail, 6 + 2UL * (ulong)num) || !memory.InRange((ulong)used, 6 + 8UL * (ulong)num))
            return -22;
        // The rings' alignments (virtio 1.x, 2.7): the host reads and writes their indexes with
        // acquire and release accesses, which fault on arm64 at an address that is not aligned.
        if ((desc & 15) != 0 || (avail & 1) != 0 || (used & 3) != 0) return -22;
        // The three areas are apart (virtio 1.x, 2.7): the device writes the used ring, and one
        // that covers the available ring's index would make a chain available for each it returns.
        ulong dEnd = (ulong)desc + 16UL * (ulong)num, aEnd = (ulong)avail + 6 + 2UL * (ulong)num, uEnd = (ulong)used + 6 + 8UL * (ulong)num;
        if (Overlap((ulong)desc, dEnd, (ulong)avail, aEnd) || Overlap((ulong)desc, dEnd, (ulong)used, uEnd) || Overlap((ulong)avail, aEnd, (ulong)used, uEnd))
            return -22;
        d.Queues[index] = new Virtqueue(index, num, (ulong)desc, (ulong)avail, (ulong)used, memory, q => Pushed(d, q));
        return 0;
    }

    private static bool Overlap(ulong a, ulong aEnd, ulong b, ulong bEnd) => a < bEnd && b < aEnd;

    public void Notify(int dev, int index)
    {
        if (At(dev) is not { } d || (uint)index >= (uint)d.Queues.Length || d.Queues[index] is not { } q) return;
        try
        {
            d.Model.Notify(q);
        }
        catch (InvalidDataException)
        {
            // A malformed chain: the device needs a reset.
            d.Status |= StatusNeedsReset;
            DropQueues(d);
        }
    }

    public int Interrupt(int dev) => At(dev) is { } d ? Interlocked.Exchange(ref d.Isr, 0) : 0;

    internal static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
}
