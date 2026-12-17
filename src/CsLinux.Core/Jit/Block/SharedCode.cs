namespace CsLinux.Jit.Block;

/// <summary>
/// The code pages that the CPUs of one SMP machine have said changed (IC IVAU), for each other's
/// <see cref="BlockCpu"/>: each has translations of its own, and drops what another CPU's IC IVAU
/// named before it runs guest code again (at its next kw_run, as kwemu's code epoch does). A
/// thread that waits for new code on another CPU leaves kw_run at least at its next interrupt or
/// budget's end; membarrier's sync-core IPI makes that at once.
/// </summary>
internal sealed class SharedCode
{
    private const int Size = 1024;
    private readonly (ulong Lin, object By)[] _log = new (ulong, object)[Size];
    private long _seq;

    // ---- one x64 arena for all CPUs (CSLINUX_BBJIT_ARENA=shared) ----------------------------

    private NativeCode? _arena;
    private readonly Dictionary<ulong, Dictionary<ulong, (nint Code, nint Stale, (ulong Pc, uint[] Words)[] Blocks)>> _made = [];

    /// <summary>The CPUs' one arena, made by the first that asks.</summary>
    public NativeCode Arena(Func<NativeCode> make)
    {
        lock (_made) return _arena ??= make();
    }

    /// <summary>Records code a CPU made for the region at pc in page lin, made from blocks.</summary>
    public void Made(ulong pc, ulong lin, nint code, nint stale, (ulong Pc, Insn[] Code)[] blocks)
    {
        var words = Array.ConvertAll(blocks, b => (b.Pc, Array.ConvertAll(b.Code, i => i.W)));
        lock (_made)
        {
            ref var page = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_made, lin, out _);
            (page ??= [])[pc] = (code, stale, words);
        }
        int h = MadeIndex(pc);
        Interlocked.Or(ref _madeBits[h >> 6], 1UL << h);
    }

    /// <summary>Code made for the region at pc in page lin, and what it was made from.</summary>
    public (nint Code, nint Stale, (ulong Pc, uint[] Words)[] Blocks)? FindArena(ulong pc, ulong lin)
    {
        lock (_made) return _made.TryGetValue(lin, out var page) && page.TryGetValue(pc, out var m) ? m : null;
    }

    /// <summary>Drops what was made from page lin (it changed).</summary>
    public void DropArena(ulong lin)
    {
        lock (_made) _made.Remove(lin);
    }

    private readonly ulong[] _madeBits = new ulong[1 << 14];

    private static int MadeIndex(ulong pc) => (int)((pc >> 2) * 0x9E3779B97F4A7C15UL >> 44);

    /// <summary>Whether some CPU may have made code for a region at pc (false: none did).</summary>
    public bool MayHave(ulong pc)
    {
        int h = MadeIndex(pc);
        return (Volatile.Read(ref _madeBits[h >> 6]) >> h & 1) != 0;
    }

    /// <summary>How many pages were named so far: a CPU that has seen fewer catches up.</summary>
    public long Seq => Volatile.Read(ref _seq);

    /// <summary>Says that the code in linear page lin changed, on the CPU <paramref name="by"/>.</summary>
    public void Publish(ulong lin, object by)
    {
        lock (_log)
        {
            _log[_seq & (Size - 1)] = (lin, by);
            Volatile.Write(ref _seq, _seq + 1);
        }
    }

    /// <summary>
    /// Adds the pages other CPUs named since <paramref name="seen"/> to <paramref name="pages"/> and
    /// moves seen on; false if more were named than the log keeps (drop everything).
    /// </summary>
    public bool Since(ref long seen, object self, List<ulong> pages)
    {
        lock (_log)
        {
            long now = _seq;
            bool all = now - seen > Size;
            for (long s = all ? now : seen; s < now; s++)
            {
                var (lin, by) = _log[s & (Size - 1)];
                if (by != self) pages.Add(lin);
            }
            seen = now;
            return !all;
        }
    }
}
