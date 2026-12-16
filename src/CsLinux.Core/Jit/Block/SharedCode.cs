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
