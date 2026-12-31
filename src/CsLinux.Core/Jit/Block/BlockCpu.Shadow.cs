using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Jit.Block;

/// <summary>
/// Shadow runs: translated code checked against kwemu, the reference. A shadow run runs a
/// translation from a saved state, puts the registers and the memory it wrote back as they were,
/// has kwemu run as many instructions, and compares the two. kwemu's result stands, so a wrong
/// translation never reaches the guest in a run it checks. On a divergence the CPU writes a bundle (the
/// region's words, its input registers and every page it touched, both results) that
/// scripts/bbjit-repro.py turns into a guest program that shows the divergence by itself, then
/// quarantines the region's start (kwemu runs it from then on) or stops the process.
/// </summary>
/// <remarks>
/// <para>
/// CSLINUX_BBJIT_VERIFY: <c>1</c> checks every block on its own (no regions), <c>regions</c> (or
/// <c>all</c>) every region, and <c>sample</c> or <c>sample:N</c> each translation's first run and
/// one dispatcher entry in N (997 by default) with links on, cheap enough for normal runs. After a divergence in sample mode every region is
/// checked on its own for a while (<see cref="BisectRuns"/> entries), so that a translation that
/// goes wrong again is found by itself, not as part of a chain.
/// </para>
/// <para>
/// CSLINUX_BBJIT_ON_DIVERGENCE: <c>quarantine</c> (default), <c>report</c> (keep the translation),
/// <c>disable</c> (no more translation on this CPU) or <c>abort</c> (stop the process at once, with the bundle written). CSLINUX_BBJIT_BUNDLE_DIR: where
/// bundles go (default: the temp directory's cslinux-bbjit).
/// </para>
/// <para>
/// The memory a run touches is found through the TLB: it is emptied before the translated run, so
/// each page's first access misses and <see cref="Snapshot"/> copies the page before the access.
/// Only one CPU: on an SMP machine other CPUs write the same memory meanwhile, so there only blocks that
/// write no memory are checked (<see cref="Block.Pure"/>), and a run that would store (in a region
/// it links to) leaves for kwemu at the store. A device may write a page the run also
/// wrote (a virtqueue's): the page is put back word by word, only the words the run changed.
/// </para>
/// </remarks>
internal sealed unsafe partial class BlockCpu
{
    private const ulong RegsFpcr = 268, RegsFpsr = 272;
    /// <summary>FPSR's QC and cumulative exception flags.</summary>
    private const uint FpsrFlags = 0x0800009f;

    private static readonly string? s_verifyEnv = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_VERIFY");

    /// <summary>Any shadow runs: blocks keep their words for bundles.</summary>
    private static readonly bool s_shadow = s_verifyEnv is "1" or "blocks" or "regions" or "all" || SampleEvery(s_verifyEnv) > 0;

    /// <summary>
    /// Shadow runs compare kwemu running as many instructions as the budget says the translated
    /// run took: every block charges its own (<see cref="NativeEmitter.BudgetCharges"/>).
    /// </summary>
    internal static bool ExactBudget => s_deterministic || s_shadow;

    /// <summary>CSLINUX_BBJIT_VERIFY=1: blocks are translated alone, not in regions.</summary>
    private static readonly bool s_verifyBlocksOnly = s_verifyEnv is "1" or "blocks";

    /// <summary>
    /// CSLINUX_BBJIT_DETERMINISTIC=1: code is made on the guest's thread when a block reaches the
    /// threshold (no workers, no IL on the pool), so that the same guest run translates the same code at
    /// the same instruction, and a sampled shadow run checks the same entry.
    /// </summary>
    internal static bool s_deterministic = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_DETERMINISTIC") == "1";

    private static readonly string s_onDivergence = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_ON_DIVERGENCE") switch
    {
        "abort" => "abort",
        "report" => "report",
        "disable" => "disable",
        _ => "quarantine",
    };

    /// <summary>
    /// CSLINUX_BBJIT_INJECT=movz-dead, for testing the checks: the translator takes MOVZ Xd, #0xdead
    /// (<see cref="InjectWord"/>) for MOVZ Xd, #0xdeac, a wrong translation that kwemu does not share.
    /// </summary>
    private static readonly bool s_inject = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_INJECT") == "movz-dead";

    private const uint InjectWord = 0xd29bd5a0;

    /// <summary>CSLINUX_BBJIT_INJECT=crash: the dispatcher calls a fault in the arena before running a translation of MOVZ Xd, #0xdead (tests <see cref="JitCrash"/>).</summary>
    private static readonly bool s_injectCrash = Environment.GetEnvironmentVariable("CSLINUX_BBJIT_INJECT") == "crash";

    /// <summary>The pages a shadow run may touch before it stops (the access goes to kwemu).</summary>
    private const int MaxSnaps = 64;

    /// <summary>Bundles one process writes at most.</summary>
    private const int MaxBundles = 16;

    /// <summary>Dispatcher entries checked one at a time after a sampled divergence.</summary>
    private const long BisectRuns = 200_000;

    private static int s_bundles;

    /// <summary>Every block or region that runs is checked, alone (no links, no jump cache entries).</summary>
    private bool _verifyAll = s_verifyEnv is "1" or "blocks" or "regions" or "all";

    private readonly int _sampleEvery = SampleEvery(s_verifyEnv);
    private int _sampleTick;
    private long _bisectLeft;

    /// <summary>A divergence turned translation off (CSLINUX_BBJIT_ON_DIVERGENCE=disable).</summary>
    private bool _disabled;

    /// <summary>Start pcs whose translations diverged: kwemu runs them.</summary>
    private HashSet<ulong>? _quarantine;

    /// <summary>The pages the shadow run under way touched, by linear address (null: none under way).</summary>
    private List<Snap>? _snaps;

    /// <summary>Shadow runs and divergences, for the trace and the tests.</summary>
    internal long ShadowRuns, Divergences;

    private sealed class Snap(ulong va, ulong lin, byte[] before)
    {
        public readonly ulong Va = va, Lin = lin;
        public readonly byte[] Before = before;
        public byte[]? Translated;
        public bool Write;
    }

    /// <summary>A guest register file: what a run starts from or ends in.</summary>
    private sealed class CpuState
    {
        public readonly ulong[] X = new ulong[32];
        public ulong Pc, Tpidr;
        public uint Nzcv, Fpcr, Fpsr;
        public readonly byte[] V = new byte[512];
    }

    private static int SampleEvery(string? v)
    {
        if (v == "sample") return 997;
        if (v != null && v.StartsWith("sample:", StringComparison.Ordinal) && int.TryParse(v.AsSpan(7), out int n) && n > 0) return n;
        return 0;
    }

    /// <summary>Whether b's run that starts now is a shadow run.</summary>
    private bool ShadowDue(Block b)
    {
        if (!_verifyAll)
        {
            if (_sampleEvery == 0) return false;
            // Each translation's first run (always from here: links to it are made as it runs), then
            // one entry in N: a loop that runs in one entry (a region's own) is checked all the same.
            if (b.Shadowed && ++_sampleTick < _sampleEvery) return false;
            if (b.Shadowed) _sampleTick = 0;
            b.Shadowed = true;
        }
        else if (_bisectLeft > 0 && --_bisectLeft == 0)
        {
            // Back to sampling: links and the jump cache fill again as code runs.
            _verifyAll = false;
            if (s_trace) Console.Error.WriteLine("bbjit: shadow: back to sampling");
        }
        return _shared == null || b.Pure;
    }

    /// <summary>Empties the TLB: the sets filled since it was last emptied, if few (each once: <see cref="_filledBits"/>).</summary>
    private void ClearFilled()
    {
        if (_filled.Count > L.TlbSets / 8)
        {
            ClearTlb();
            return;
        }
        foreach (ushort i in _filled)
        {
            ClearSet(i);
            _filledBits[i >> 6] &= ~(1UL << i);
        }
        _filled.Clear();
        DropStack();
        _c.TlbClears++;
    }

    /// <summary>A shadow run's first access to a page: its copy, before it changes; false once a run has touched too many.</summary>
    private bool Snapshot(ulong va, ulong lin, bool write)
    {
        // On an SMP machine the run makes no store: putting a page back would undo what other CPUs
        // stored meanwhile (a lock word: guests hung). A region without stores is all that is
        // checked there, but with links on the run goes on into others: it leaves for kwemu here.
        if (write && _shared != null) return false;
        foreach (var s in _snaps!)
            if (s.Lin == lin)
            {
                s.Write |= write;
                return true;
            }
        if (_snaps.Count >= MaxSnaps) return false;
        _snaps.Add(new Snap(va & ~0xfffUL, lin, new ReadOnlySpan<byte>(_base + lin, PageSize).ToArray()) { Write = write });
        return true;
    }

    private CpuState Capture(ulong regs, ulong pc)
    {
        var st = new CpuState { Pc = pc };
        new ReadOnlySpan<ulong>(X, 32).CopyTo(st.X);
        BlockOps.LoadFlags((nint)_s);
        st.Nzcv = *(uint*)(_s + L.Nzcv) & 0xf0000000;
        st.Tpidr = *(ulong*)(_s + L.Tpidr);
        st.Fpcr = Le32(regs + RegsFpcr);
        st.Fpsr = Le32(regs + RegsFpsr);
        new ReadOnlySpan<byte>(_base + regs + RegsV, 512).CopyTo(st.V);
        return st;
    }

    private void Restore(CpuState st, ulong regs)
    {
        st.X.CopyTo(new Span<ulong>(X, 32));
        *(uint*)(_s + L.Nzcv) = st.Nzcv;
        *(int*)(_s + L.FlagKind) = 0;
        *(ulong*)(_s + L.Tpidr) = st.Tpidr;
        Put32(regs + RegsFpcr, st.Fpcr);
        Put32(regs + RegsFpsr, st.Fpsr);
        st.V.CopyTo(new Span<byte>(_base + regs + RegsV, 512));
        _pc = st.Pc;
    }

    /// <summary>
    /// Runs b translated from the current state, then puts the state back and has kwemu run as many
    /// instructions, and compares; kwemu's result stands. False: kwemu ended in an event (its kind in
    /// the struct kw_cpu).
    /// </summary>
    private bool Shadow(Block b, ulong cpu, ulong regs, ref ulong left)
    {
        ShadowRuns++;
        var input = Capture(regs, _pc);
        ulong ex = *(ulong*)(_s + L.ExAddr), exVal = *(ulong*)(_s + L.ExVal);
        long lim = (long)Math.Min(left, (ulong)MaxRun);
        // Each page's first access misses, and is copied before it is made (Fill).
        ClearFilled();
        _snaps = [];
        Budget = lim;
        *(ulong*)(_s + L.Counter) = Le64(cpu + CpuICount) + (ulong)lim;
        ulong next;
        List<Snap> snaps;
        try
        {
            next = Invoke(b);
        }
        finally
        {
            snaps = _snaps;
            _snaps = null;
        }
        _linesDirty = true;
        int reason = Reason;
        Reason = 0;
        // An exit that asked to be linked to what runs next: not from here (kwemu's pc may be another),
        // and not left for the next run's exit to be taken for.
        *(int*)(_s + L.LinkSite) = 0;
        ulong ran = (ulong)(lim - Budget);
        var translated = Capture(regs, next);
        // The memory back as it was: the words the run changed (a device may have written others meanwhile).
        foreach (var s in snaps)
        {
            s.Translated = new ReadOnlySpan<byte>(_base + s.Lin, PageSize).ToArray();
            if (!s.Write) continue;
            ulong* page = (ulong*)(_base + s.Lin);
            fixed (byte* before = s.Before)
                for (int i = 0; i < PageSize / 8; i++)
                    if (page[i] != ((ulong*)before)[i]) page[i] = ((ulong*)before)[i];
        }
        Restore(input, regs);
        *(ulong*)(_s + L.ExAddr) = ex;
        *(ulong*)(_s + L.ExVal) = exVal;
        if (ran == 0)
        {
            if (reason == Exit.Kwemu) return KwemuRun(cpu, regs, ref left, 1, out _);
            return Cold(cpu, regs, ref left, out _);
        }
        StoreRegs(regs);
        Put64(cpu + CpuBudget, ran);
        uint ev = (uint)Kwemu(cpu, regs);
        ulong retired = ran - Le64(cpu + CpuBudget);
        left = retired >= left ? 0 : left - retired;
        _c.Kwemu += (long)retired;
        LoadRegs(regs);
        var kwemu = Capture(regs, _pc);
        // An interrupt kwemu took first leaves nothing to compare; an SVC both ran ends both alike.
        // Nor does a fault kwemu took before the translated run's end: the kernel clears a page's
        // accessed bit without a TLB flush (as hardware lets it), so kwemu, whose TLB starts empty
        // here, faults where the translated run's TLB still held the page.
        bool comparable = ev != EvInterrupt && !(ev == EvFault && retired < ran);
        // On an SMP machine neither run stores (Snapshot), so a page that changed since its copy
        // was written by another CPU meanwhile: the two runs may have read different values. Their
        // registers are compared only if none did, and memory not at all (another CPU may write
        // a page while it is compared).
        bool smp = _shared != null;
        if (comparable && smp)
            foreach (var s in snaps)
                if (!s.Translated.AsSpan().SequenceEqual(s.Before) || !new ReadOnlySpan<byte>(_base + s.Lin, PageSize).SequenceEqual(s.Before))
                {
                    comparable = false;
                    break;
                }
        bool syscall = ev == EvSyscall && reason == Exit.Syscall && retired == ran;
        if (comparable)
        {
            var diffs = new List<string>();
            if (ev != EvBudget && !syscall || retired != ran) diffs.Add($"kwemu stopped with event {ev} after {retired} of {ran}");
            Compare(translated, kwemu, ev == EvBudget || syscall, reason == Exit.Kwemu ? RerunWrites(cpu, next) : 0, diffs);
            foreach (var s in smp ? [] : snaps)
            {
                // kwemu wrote what it wrote: a copy that differs from the translated run's is a divergence.
                var now = new ReadOnlySpan<byte>(_base + s.Lin, PageSize);
                if (now.SequenceEqual(s.Translated)) continue;
                int shown = 0;
                for (int i = 0; i < PageSize; i += 8)
                {
                    ulong t = BinaryPrimitives.ReadUInt64LittleEndian(s.Translated.AsSpan(i)), k = BinaryPrimitives.ReadUInt64LittleEndian(now[i..]);
                    if (t == k) continue;
                    if (shown++ < 8) diffs.Add($"[{s.Va + (ulong)i:x}]: {t:x16} kwemu {k:x16} (was {BinaryPrimitives.ReadUInt64LittleEndian(s.Before.AsSpan(i)):x16})");
                }
                if (shown > 8) diffs.Add($"page {s.Va:x}: {shown - 8} more words differ");
            }
            if (diffs.Count > 0) Diverged(b, input, translated, kwemu, snaps, diffs, ran, reason, ev);
        }
        // Code pages kwemu may have written (a diverging run's stores): their translations go.
        foreach (var s in snaps)
            if (_pages.ContainsKey(s.Lin) && !new ReadOnlySpan<byte>(_base + s.Lin, PageSize).SequenceEqual(s.Before)) DropPage(s.Lin);
        if (ev != EvBudget || retired != ran)
        {
            Put64(cpu + CpuBudget, left);
            return false;
        }
        return true;
    }

    /// <summary>
    /// What translated code that left for kwemu at pc may have changed without it showing: at an
    /// exclusive load whose sequence kwemu runs again (<see cref="Rerunnable(uint*, int, out ulong)"/>),
    /// the registers (bit 32: the flags) the sequence writes before it reads them.
    /// </summary>
    private ulong RerunWrites(ulong cpu, ulong pc)
    {
        if ((pc & 3) != 0 || !FetchPage(cpu, pc, out ulong lin)) return 0;
        uint* words = (uint*)(_base + lin + (pc & 0xfff));
        var ld = A64.Decode(words[0]);
        if (ld.Op != Op.LoadStore || ld.Excl != 1 || !ld.Load) return 0;
        return Rerunnable(words, (int)((PageSize - (pc & 0xfff)) / 4), out ulong written) ? written : 0;
    }

    private static void Compare(CpuState t, CpuState k, bool pc, ulong ignore, List<string> diffs)
    {
        for (int r = 0; r < 32; r++)
            if (t.X[r] != k.X[r] && (r == 31 || (ignore >> r & 1) == 0)) diffs.Add($"{(r == 31 ? "sp" : "x" + r)}: {t.X[r]:x} kwemu {k.X[r]:x}");
        if (pc && t.Pc != k.Pc) diffs.Add($"pc: {t.Pc:x} kwemu {k.Pc:x}");
        if (t.Nzcv != k.Nzcv && (ignore >> 32 & 1) == 0) diffs.Add($"nzcv: {t.Nzcv:x8} kwemu {k.Nzcv:x8}");
        if (t.Tpidr != k.Tpidr) diffs.Add($"tpidr: {t.Tpidr:x} kwemu {k.Tpidr:x}");
        if (t.Fpcr != k.Fpcr) diffs.Add($"fpcr: {t.Fpcr:x8} kwemu {k.Fpcr:x8}");
        // An x64 host misses the underflow (3) of a result rounded up to the least normal number.
        uint flags = !NativeCode.IsArm64 && (k.Fpsr & 8) != 0 ? FpsrFlags & ~8u : FpsrFlags;
        if (((t.Fpsr ^ k.Fpsr) & flags) != 0) diffs.Add($"fpsr: {t.Fpsr:x8} kwemu {k.Fpsr:x8}");
        for (int v = 0; v < 32; v++)
            if (!t.V.AsSpan(16 * v, 16).SequenceEqual(k.V.AsSpan(16 * v, 16)))
                diffs.Add($"v{v}: {Hex(t.V.AsSpan(16 * v, 16))} kwemu {Hex(k.V.AsSpan(16 * v, 16))}");
    }

    private static string Hex(ReadOnlySpan<byte> b)
    {
        // As a 128-bit number: the high byte first.
        var sb = new StringBuilder(2 * b.Length);
        for (int i = b.Length - 1; i >= 0; i--) sb.Append(b[i].ToString("x2"));
        return sb.ToString();
    }

    private void Diverged(Block b, CpuState input, CpuState translated, CpuState kwemu, List<Snap> snaps, List<string> diffs, ulong ran, int reason, uint ev)
    {
        Divergences++;
        string? path = null;
        if (Interlocked.Increment(ref s_bundles) <= MaxBundles)
        {
            try
            {
                path = WriteBundle(b, input, translated, kwemu, snaps, diffs, ran, reason, ev);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"bbjit: divergence bundle not written: {e.Message}");
            }
        }
        string words = string.Join(' ', (b.Words ?? []).Select(w => w.ToString("x8")));
        Console.Error.WriteLine($"bbjit: DIVERGENCE at {b.Pc:x} [{words}]{(b.MoreWords is { Length: > 0 } m ? $" (+{m.Length} blocks)" : "")} ran {ran} reason {reason}: {string.Join("; ", diffs.Take(12))}");
        if (path != null) Console.Error.WriteLine($"bbjit: bundle {path} (scripts/bbjit-repro.py makes a guest program of it)");
        switch (s_onDivergence)
        {
            case "abort":
                Console.Error.Flush();
                Environment.FailFast($"bbjit: translated code diverged from kwemu at {b.Pc:x} (CSLINUX_BBJIT_ON_DIVERGENCE=abort)");
                break;
            case "disable":
                // No more translations on this CPU: kwemu runs everything from here on.
                _disabled = true;
                Console.Error.WriteLine("bbjit: translation off for the rest of this run (CSLINUX_BBJIT_ON_DIVERGENCE=disable)");
                Reset();
                break;
            case "quarantine":
                (_quarantine ??= []).Add(b.Pc);
                // Every translation goes (the region may be in others' links and regions), and comes
                // back without this start.
                Reset();
                break;
        }
        if (_sampleEvery > 0 && !_verifyAll)
        {
            // Sampled runs chain through links: each region alone now, to find the one at fault.
            _verifyAll = true;
            _bisectLeft = BisectRuns;
            Unlink("shadow");
            NewEpoch();
        }
    }

    private static string BundleDir() =>
        Environment.GetEnvironmentVariable("CSLINUX_BBJIT_BUNDLE_DIR") is { Length: > 0 } d ? d : Path.Combine(Path.GetTempPath(), "cslinux-bbjit");

    private string WriteBundle(Block b, CpuState input, CpuState translated, CpuState kwemu, List<Snap> snaps, List<string> diffs, ulong ran, int reason, uint ev)
    {
        string dir = BundleDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"divergence-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{s_bundles}.json");
        using var stream = File.Create(path);
        using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        w.WriteStartObject();
        w.WriteString("kind", "divergence");
        w.WriteNumber("format", 1);
        w.WriteString("version", typeof(BlockCpu).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?");
        w.WriteString("os", RuntimeInformation.OSDescription);
        w.WriteString("arch", RuntimeInformation.ProcessArchitecture.ToString());
        w.WriteBoolean("nativeAot", !RuntimeFeature.IsDynamicCodeSupported);
        w.WriteString("backend", b.Native != 0 ? (NativeCode.IsArm64 ? "arm64" : "x64") : "il");
        w.WriteBoolean("smp", _shared != null);
        w.WriteBoolean("deterministic", s_deterministic);
        w.WriteStartObject("env");
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string k && k.StartsWith("CSLINUX_", StringComparison.Ordinal)) w.WriteString(k, e.Value as string);
        w.WriteEndObject();
        w.WriteString("pc", $"0x{b.Pc:x}");
        w.WriteNumber("ran", ran);
        w.WriteNumber("reason", reason);
        w.WriteNumber("kwemuEvent", ev);
        w.WriteStartArray("blocks");
        WriteBlock(w, b.Pc, b.Words ?? []);
        foreach (var (pc, words) in b.MoreWords ?? []) WriteBlock(w, pc, words);
        w.WriteEndArray();
        w.WriteStartArray("diffs");
        foreach (var d in diffs) w.WriteStringValue(d);
        w.WriteEndArray();
        WriteState(w, "input", input);
        WriteState(w, "translated", translated);
        WriteState(w, "kwemu", kwemu);
        w.WriteStartArray("pages");
        foreach (var s in snaps)
        {
            w.WriteStartObject();
            w.WriteString("va", $"0x{s.Va:x}");
            w.WriteBoolean("write", s.Write);
            w.WriteBase64String("before", s.Before);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
        return path;
    }

    private static void WriteBlock(Utf8JsonWriter w, ulong pc, uint[] words)
    {
        w.WriteStartObject();
        w.WriteString("pc", $"0x{pc:x}");
        w.WriteStartArray("words");
        foreach (uint x in words) w.WriteStringValue(x.ToString("x8"));
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteState(Utf8JsonWriter w, string name, CpuState st)
    {
        w.WriteStartObject(name);
        w.WriteStartArray("x");
        for (int r = 0; r < 31; r++) w.WriteStringValue($"0x{st.X[r]:x}");
        w.WriteEndArray();
        w.WriteString("sp", $"0x{st.X[31]:x}");
        w.WriteString("pc", $"0x{st.Pc:x}");
        w.WriteString("nzcv", $"0x{st.Nzcv:x8}");
        w.WriteString("tpidr", $"0x{st.Tpidr:x}");
        w.WriteString("fpcr", $"0x{st.Fpcr:x8}");
        w.WriteString("fpsr", $"0x{st.Fpsr:x8}");
        w.WriteStartArray("v");
        for (int v = 0; v < 32; v++) w.WriteStringValue(Hex(st.V.AsSpan(16 * v, 16)));
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
