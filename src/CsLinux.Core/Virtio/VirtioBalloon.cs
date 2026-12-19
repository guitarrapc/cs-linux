using System.Buffers.Binary;

namespace CsLinux.Virtio;

/// <summary>
/// A virtio memory balloon (virtio spec 5.5) for its free page reporting alone: the guest's stock
/// <c>virtio_balloon</c> driver, with the kernel's page reporting (<c>CONFIG_PAGE_REPORTING</c>),
/// names blocks of memory its page allocator holds free (2^<c>page_reporting_order</c> pages each),
/// and the host gives the memory behind them back to the operating system while the guest runs
/// (<see cref="Wasm2Cs.Runtime.LinearMemory.Discard"/>). This is how nwtgck/kakuji and mayuki/Rulidot
/// return guest memory; without it, a page the guest touched once stays in the host process for as
/// long as the machine runs.
/// </summary>
/// <remarks>
/// Only VIRTIO_BALLOON_F_REPORTING is offered. The balloon never inflates (<c>num_pages</c> stays 0),
/// so the inflate and deflate queues get only what a driver sends of its own, which is acknowledged.
/// No VIRTIO_BALLOON_F_PAGE_POISON: a kernel that poisons or zeroes the pages it frees needs their
/// content kept, and its driver turns reporting off by itself; unkernel's kernel does neither.
/// A report is a chain of device-writable buffers, each a run of free pages (a physical address,
/// which is an offset into the kernel's memory, and a length). The driver keeps those pages off its
/// free lists until the chain comes back, so nothing touches them meanwhile; the chain goes back at
/// once, inside the notify, so a snapshot's park never sees a report in flight. A reported page
/// reads as zeros afterwards, which Linux does not mind (it assumes nothing of a free page).
/// A kernel built without the driver never binds the device and nothing changes.
/// </remarks>
internal sealed class VirtioBalloon(Func<ulong, ulong, ulong> discard) : IVirtioDevice
{
    /// <summary>VIRTIO_ID_BALLOON.</summary>
    public const int Id = 5;
    /// <summary>VIRTIO_BALLOON_F_REPORTING.</summary>
    public const ulong FeatureReporting = 1UL << 5;
    // With VIRTIO_BALLOON_F_REPORTING alone the driver makes inflate (0), deflate (1) and reporting
    // (kwvirtio numbers the queues it makes in order, without the stats and free page hint queues).
    private const int ReportingQueue = 2;
    // num_pages, actual, free_page_hint_cmd_id, poison_val
    private const int ConfigSize = 16;

    private long _reports, _reportedBytes, _discardedBytes;
    private uint _actual;

    public int DeviceId => Id;

    public ulong Features => FeatureReporting;

    // The reporting queue must hold PAGE_REPORTING_CAPACITY (32) buffers, or the driver refuses it.
    public int[] QueueSizes { get; } = [128, 128, 128];

    public FreePageReportingStatistics Statistics =>
        new(Interlocked.Read(ref _reports), Interlocked.Read(ref _reportedBytes), Interlocked.Read(ref _discardedBytes));

    /// <summary>The balloon's size the driver last wrote (kept in a snapshot).</summary>
    public uint Actual
    {
        get => _actual;
        set => _actual = value;
    }

    public byte[] Config()
    {
        var c = new byte[ConfigSize];
        // num_pages 0: the balloon is to stay empty.
        BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(4), _actual);
        return c;
    }

    public void ConfigWrite(int offset, ReadOnlySpan<byte> data)
    {
        // The driver writes "actual" only.
        if (offset == 4 && data.Length >= 4) _actual = BinaryPrimitives.ReadUInt32LittleEndian(data);
    }

    public void Reset() => _actual = 0;

    public void Notify(Virtqueue q)
    {
        while (q.Pop() is { } chain)
        {
            if (q.Index == ReportingQueue) Report(chain);
            // inflate and deflate: page numbers the balloon never asked for, acknowledged as they are
            q.Push(chain, 0);
        }
    }

    private void Report(VirtqChain chain)
    {
        if (chain.Readable.Count > 0) throw new InvalidDataException("balloon: a free page report with a readable buffer");
        long reported = 0, discarded = 0;
        foreach (var b in chain.Writable)
        {
            reported += b.Len;
            discarded += (long)discard(b.Addr, b.Len);
        }
        Interlocked.Increment(ref _reports);
        Interlocked.Add(ref _reportedBytes, reported);
        Interlocked.Add(ref _discardedBytes, discarded);
    }
}
