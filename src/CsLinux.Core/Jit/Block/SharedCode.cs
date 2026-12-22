using System.Runtime.InteropServices;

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

    // ---- one arena for all CPUs (SMP; CSLINUX_BBJIT_ARENA=cpu turns it off) -------------------------------------

    private NativeCode? _arena;
    private int _arenaNo;
    private readonly Dictionary<NativeCode, int> _users = [];

    /// <summary>Which arena is the current one: a CPU that runs an older one moves to it (<see cref="Switch"/>).</summary>
    public int ArenaNo => Volatile.Read(ref _arenaNo);

    /// <summary>
    /// The arena to make code in from now on, a new one if full is still the current one: the
    /// others' code stays where it is until each CPU has moved (<see cref="Switch"/>).
    /// </summary>
    public void Full(NativeCode full, Func<NativeCode> make)
    {
        lock (_made)
        {
            if (_arena != full) return;
            _arena = make();
            _users[_arena] = 0;
            ClearMade();
            Array.Clear(_madeBits);
            Volatile.Write(ref _arenaNo, _arenaNo + 1);
        }
    }

    /// <summary>
    /// Moves a CPU that runs none of old's code now (it dropped its translations) to the current
    /// arena; old goes once no CPU is on it.
    /// </summary>
    public (NativeCode Arena, int No) Switch(NativeCode old)
    {
        lock (_made)
        {
            var cur = _arena!;
            if (cur == old) return (cur, _arenaNo);
            _users[cur] = _users.GetValueOrDefault(cur) + 1;
            if (--_users[old] == 0)
            {
                _users.Remove(old);
                old.Dispose();
            }
            return (cur, _arenaNo);
        }
    }

    /// <summary>The CPUs' one arena, made by the first that asks, and its number.</summary>
    public (NativeCode Arena, int No) Arena(Func<NativeCode> make)
    {
        lock (_made)
        {
            _arena ??= make();
            _users[_arena] = _users.GetValueOrDefault(_arena) + 1;
            return (_arena, _arenaNo);
        }
    }

    /// <summary>
    /// Code made in the current arena, by linear page and pc: its entry, stale label, and what it
    /// was made from in native memory (no work for the GC): the block count, {pc, length} each,
    /// then the instruction words.
    /// </summary>
    private readonly Dictionary<ulong, Dictionary<ulong, (nint Code, nint Stale, nint From)>> _made = [];

    /// <summary>Records code a CPU made in arena for the region at pc in page lin, made from blocks.</summary>
    public unsafe void Made(NativeCode arena, ulong pc, ulong lin, nint code, nint stale, (ulong Pc, Insn[] Code)[] blocks)
    {
        int words = 0;
        foreach (var (_, c) in blocks) words += c.Length;
        var from = (ulong*)NativeMemory.Alloc((nuint)(8 + 16 * blocks.Length + 4 * words));
        from[0] = (ulong)blocks.Length;
        uint* w = (uint*)(from + 1 + 2 * blocks.Length);
        for (int i = 0; i < blocks.Length; i++)
        {
            from[1 + 2 * i] = blocks[i].Pc;
            from[2 + 2 * i] = (ulong)blocks[i].Code.Length;
            foreach (var insn in blocks[i].Code) *w++ = insn.W;
        }
        lock (_made)
        {
            // Made in an arena that is no longer the current one: it goes with that arena.
            if (arena != _arena)
            {
                NativeMemory.Free(from);
                return;
            }
            ref var page = ref CollectionsMarshal.GetValueRefOrAddDefault(_made, lin, out _);
            ref var e = ref CollectionsMarshal.GetValueRefOrAddDefault(page ??= [], pc, out bool had);
            if (had) NativeMemory.Free((void*)e.From);
            e = (code, stale, (nint)from);
        }
        int h = MadeIndex(pc);
        Interlocked.Or(ref _madeBits[h >> 6], 1UL << h);
    }

    /// <summary>Whether code was made in arena (the current one) for the region at pc in page lin.</summary>
    public bool Has(NativeCode arena, ulong pc, ulong lin)
    {
        if (!MayHave(pc)) return false;
        lock (_made) return arena == _arena && _made.TryGetValue(lin, out var page) && page.ContainsKey(pc);
    }

    /// <summary>
    /// The code made for the region at pc in page lin (at host address page), if arena is the
    /// current one, the code is not guarded and its instructions are still those in the page; its
    /// blocks' {pc, length} go to blocks.
    /// </summary>
    public unsafe bool TryAdopt(NativeCode arena, ulong pc, ulong lin, byte* page, List<(ulong Pc, int Length)> blocks, out nint code, out nint stale)
    {
        code = stale = 0;
        if (!MayHave(pc)) return false;
        lock (_made)
        {
            if (arena != _arena || !_made.TryGetValue(lin, out var p) || !p.TryGetValue(pc, out var e)) return false;
            if (NativeCode.IsArm64 ? *(uint*)e.Code != Arm64Emitter.GuardNop : *(byte*)e.Code != NativeEmitter.GuardNop[0]) return false;
            var from = (ulong*)e.From;
            int n = (int)from[0];
            uint* w = (uint*)(from + 1 + 2 * n);
            for (int i = 0; i < n; i++)
            {
                ulong bpc = from[1 + 2 * i];
                int len = (int)from[2 + 2 * i];
                if (!new ReadOnlySpan<uint>(page + (bpc & 0xfff), len).SequenceEqual(new ReadOnlySpan<uint>(w, len))) return false;
                w += len;
            }
            for (int i = 0; i < n; i++) blocks.Add((from[1 + 2 * i], (int)from[2 + 2 * i]));
            (code, stale) = (e.Code, e.Stale);
            return true;
        }
    }

    /// <summary>Drops what was made from page lin (it changed).</summary>
    public unsafe void DropArena(ulong lin)
    {
        lock (_made)
            if (_made.Remove(lin, out var page))
                foreach (var e in page.Values) NativeMemory.Free((void*)e.From);
    }

    private unsafe void ClearMade()
    {
        foreach (var page in _made.Values)
            foreach (var e in page.Values) NativeMemory.Free((void*)e.From);
        _made.Clear();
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

    /// <summary>For <see cref="Publish"/>: any page may have changed.</summary>
    public const ulong All = ulong.MaxValue;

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
