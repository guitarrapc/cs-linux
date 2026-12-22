using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CsLinux.Jit.Block;
using Xunit;
using Xunit.Abstractions;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Tests;

/// <summary>
/// A port of go-linux's internal/translate TestTranslationsVerify: every block (and region) the
/// translator makes of real code, and of random code, passes the machine code checker of each
/// back end that takes it (<see cref="X64Verifier"/>, <see cref="Arm64Verifier"/>), whatever the
/// host. Real code: the test guests' programs (Guest/*), statically linked arm64 executables.
/// </summary>
public sealed unsafe class JitTranslationsVerifyTests(ITestOutputHelper output) : IDisposable
{
    // Calls out of the code are only checked, never made: any addresses do.
    private readonly NativeCode _code = new(0x7100_0000, 0x7200_0000);
    // The same code for the KVM machine's guest region (guest memory at StateLayout.VmBase plus the address).
    private readonly NativeCode _region = new(0x7100_0000, 0x7200_0000) { GuestRegion = true };
    private readonly ulong* _jump = Jump();

    private static ulong* Jump() => (ulong*)NativeMemory.AlignedAlloc((nuint)(32 << L.JumpBits), 64);

    private void Setup()
    {
        if (_code.StaleStub == 0) _code.AddStaleStub((long)_jump);
        if (_region.StaleStub == 0) _region.AddStaleStub((long)_jump);
    }

    public void Dispose() => NativeMemory.AlignedFree(_jump);

    /// <summary>Counts of what the checkers were given.</summary>
    private sealed class Tally
    {
        public int Blocks, X64, Arm64, Regions, Unreached;

        public override string ToString() => $"{Blocks} blocks; x64 checked {X64}, arm64 {Arm64}; {Regions} regions; {Unreached} arm64 codes whose branches do not reach";
    }

    /// <summary>Checks the region with each back end that takes it; the reason of a refusal, else null.</summary>
    private string? Check((ulong Pc, Insn[] Code)[] blocks, Tally tally)
    {
        Setup();
        if (NativeEmitter.Handles(blocks, out _))
        {
            tally.X64++;
            if (NativeEmitter.Check(_code, (long)_jump, blocks) is { } why) return "x64: " + why;
            if (NativeEmitter.Check(_region, (long)_jump, blocks) is { } whyRegion) return "x64 guest region: " + whyRegion;
        }
        if (Arm64Emitter.Handles(blocks, out _))
        {
            tally.Arm64++;
            switch (Arm64Emitter.Check(_code, (long)_jump, blocks))
            {
                case "": tally.Unreached++; break;
                case { } why: return "arm64: " + why;
            }
        }
        return null;
    }

    /// <summary>The block the translator makes of words from k, at pc: at most to the end of pc's page.</summary>
    private static Insn[]? BlockAt(uint[] words, int k, ulong pc)
    {
        int n = Math.Min((int)((BlockCpu.PageSize - (pc & 0xfff)) / 4), words.Length - k);
        return BlockCpu.Scan(words.AsSpan(k, n), shared: false, pc);
    }

    /// <summary>
    /// The region from the block at index k, as BlockCpu.Region makes one: the blocks its branches,
    /// calls' returns and full blocks' ends lead to, within the words, up to the region's limits.
    /// </summary>
    private static (ulong Pc, Insn[] Code)[] RegionAt(uint[] words, ulong start, int k, Insn[] first)
    {
        var blocks = new List<(ulong Pc, Insn[] Code)> { (start + 4 * (ulong)k, first) };
        var seen = new HashSet<ulong> { blocks[0].Pc };
        int total = first.Length;
        for (int b = 0; b < blocks.Count; b++)
        {
            var (pc, code) = blocks[b];
            var last = code[^1];
            ulong end = pc + 4 * (ulong)code.Length, at = end - 4;
            var next = new ulong[2];
            int nn = 0;
            switch (last.Op)
            {
                case Op.B:
                    next[nn++] = at + (ulong)last.Off;
                    if (A64.Bits(last.W, 31, 31) == 1) next[nn++] = end;
                    break;
                case Op.BCond or Op.CB or Op.TB:
                    next[nn++] = at + (ulong)last.Off;
                    next[nn++] = end;
                    break;
                case Op.BR or Op.Svc:
                    break;
                default:
                    if (code.Length == 64) next[nn++] = end;
                    break;
            }
            foreach (ulong t in next.AsSpan(0, nn))
            {
                if ((t & 3) != 0 || t < start || t >= start + 4 * (ulong)words.Length || !seen.Add(t)) continue;
                var c = BlockAt(words, (int)((t - start) / 4), t);
                if (c == null || total + c.Length > BlockCpu.MaxRegionInsns || blocks.Count + 1 >= BlockCpu.MaxRegionBlocks) continue;
                total += c.Length;
                blocks.Add((t, c));
            }
        }
        return [.. blocks];
    }

    /// <summary>The executable segments of an ELF file: their addresses and words.</summary>
    private static IEnumerable<(ulong Address, uint[] Words)> Code(string path)
    {
        var f = File.ReadAllBytes(path);
        Assert.True(f.AsSpan(0, 4).SequenceEqual((ReadOnlySpan<byte>)[0x7F, (byte)'E', (byte)'L', (byte)'F']) && f[4] == 2, $"{path} is no 64-bit ELF file");
        ulong phoff = BinaryPrimitives.ReadUInt64LittleEndian(f.AsSpan(32));
        int phentsize = BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(54)), phnum = BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(56));
        for (int i = 0; i < phnum; i++)
        {
            var ph = f.AsSpan((int)phoff + i * phentsize);
            const uint load = 1, executable = 1;
            if (BinaryPrimitives.ReadUInt32LittleEndian(ph) != load || (BinaryPrimitives.ReadUInt32LittleEndian(ph[4..]) & executable) == 0) continue;
            int offset = (int)BinaryPrimitives.ReadUInt64LittleEndian(ph[8..]), size = (int)BinaryPrimitives.ReadUInt64LittleEndian(ph[32..]);
            ulong vaddr = BinaryPrimitives.ReadUInt64LittleEndian(ph[16..]);
            yield return (vaddr, MemoryMarshal.Cast<byte, uint>(f.AsSpan(offset, size & ~3)).ToArray());
        }
    }

    public static TheoryData<string> Programs => [.. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Guest")).Where(p => Path.GetExtension(p) == "").Select(p => Path.GetFileName(p))];

    // Every block the translator makes of a test guest's code, from every word, and the region from
    // each word after one that ends a block, passes the checkers.
    [Theory]
    [MemberData(nameof(Programs))]
    public void TranslationsOfRealCodeVerify(string program)
    {
        var tally = new Tally();
        foreach (var (start, words) in Code(Path.Combine(AppContext.BaseDirectory, "Guest", program)))
        {
            for (int k = 0; k < words.Length; k++)
            {
                ulong pc = start + 4 * (ulong)k;
                if (BlockAt(words, k, pc) is not { } block) continue;
                tally.Blocks++;
                if (Check([(pc, block)], tally) is { } why) Assert.Fail($"{program}: block at {pc:x}: {why}");
                // Regions from where blocks start in running code: after an instruction that ends one.
                if (k > 0 && !A64.Decode(words[k - 1]).EndsBlock) continue;
                var region = RegionAt(words, start, k, block);
                if (region.Length < 2) continue;
                tally.Regions++;
                if (Check(region, tally) is { } rwhy) Assert.Fail($"{program}: region at {pc:x} ({region.Length} blocks): {rwhy}");
            }
        }
        output.WriteLine($"{program}: {tally}");
        Assert.True(tally.Blocks > 0, $"{program}: no blocks");
    }

    // Encodings of instruction kinds the translator handles, with register fields and immediates
    // cleared: RandomWord fills those with random bits. go-linux's templates, and the
    // floating-point and SIMD kinds cs-linux's back ends take too.
    private static readonly (uint Fixed, uint Mask)[] s_templates =
    [
        (0x91000000, 0x7f800000), // add/sub (immediate), flags
        (0x8b000000, 0x7f200000), // add/sub (shifted register)
        (0x8b200000, 0x7fe00000), // add/sub (extended register)
        (0x0a000000, 0x7f000000), // logical (shifted register)
        (0x12000000, 0x7f800000), // logical (immediate)
        (0x12800000, 0x7f800000), // move wide
        (0x13000000, 0x7f800000), // bitfield
        (0x1a800000, 0x7fe00800), // conditional select
        (0x1b000000, 0x7fe00000), // 3 source
        (0x1ac00000, 0x7fe00000), // 2 source
        (0xf8400000, 0xffe00000), // LDR/STR X (unscaled, pre, post)
        (0xf9400000, 0xffc00000), // LDR X (unsigned offset)
        (0x38200800, 0x3b200c00), // register offset, any size
        (0xa9400000, 0xffc00000), // LDP X
        (0x29000000, 0x3b800000), // pairs, any
        (0x3d800000, 0xffc00000), // STR Q
        (0x18000000, 0x3b000000), // literal
        (0x14000000, 0x7c000000), // B, BL
        (0x54000000, 0xff000010), // B.cond
        (0x34000000, 0x7e000000), // CBZ/CBNZ
        (0x36000000, 0x7e000000), // TBZ/TBNZ
        (0xd61f0000, 0xff9ffc1f), // BR, BLR, RET
        (0xd4000001, 0xffe0001f), // SVC
        (0xd53bd040, 0xffffffe0), // MRS TPIDR_EL0
        (0xd51bd040, 0xffffffe0), // MSR TPIDR_EL0
        (0xd50b7420, 0xffffffe0), // DC ZVA
        (0x10000000, 0x1f000000), // ADR, ADRP
        (0x0e000c00, 0xbfe0fc00), // DUP (general)
        (0x1a400000, 0x7fe00010), // conditional compare
        (0x885f7c00, 0xbfff7c00), // LDXR / LDAXR
        (0x1e200800, 0xff200c00), // FP data-processing (2 source), single and double
        (0x1e204000, 0xff3f7c00), // FP data-processing (1 source)
        (0x1e202000, 0xff20fc07), // FCMP
        (0x1e220000, 0x7f3ffc00), // SCVTF / UCVTF (scalar, from a general register)
        (0x1e380000, 0x7f3ffc00), // FCVTZS / FCVTZU
        (0x1e260000, 0x7f36fc00), // FMOV (general)
        (0x0e200400, 0x9f200400), // SIMD three same
        (0x0e200000, 0x9f200c00), // SIMD three different
        (0x0e205800, 0x9f3ffc00), // SIMD two-register misc (CNT, NOT, ...)
        (0x0f000400, 0x9ff80400), // SIMD modified immediate
        (0x0c407000, 0xbfff7000), // LD1 (multiple structures, one register)
        (0x0c007000, 0xbfff7000), // ST1 (multiple structures, one register)
        (0x6e003c00, 0xffe0fc00), // MOV (element)
        (0x0e003c00, 0xbfe0fc00), // UMOV
    ];

    private static readonly uint[] s_stateRegisters = [16, 17, 18, 24, 25, 26, 27, 28, 29, 31];

    private static uint RandomWord(Random rng)
    {
        if (rng.Next(8) == 0) return (uint)rng.NextInt64(1L << 32);
        var (fixed_, mask) = s_templates[rng.Next(s_templates.Length)];
        uint w = (fixed_ & mask) | ((uint)rng.NextInt64(1L << 32) & ~mask);
        // Favour the registers that live in the state, and sp.
        foreach (int shift in (ReadOnlySpan<int>)[0, 5, 10, 16])
            if (rng.Next(3) == 0) w = (w & ~(31u << shift)) | (s_stateRegisters[rng.Next(s_stateRegisters.Length)] << shift);
        return (w & ~mask) | (fixed_ & mask);
    }

    // Every block the translator makes of random code passes the checkers.
    [Fact]
    public void TranslationsOfRandomCodeVerify()
    {
        var rng = new Random(12);
        var tally = new Tally();
        for (int round = 0; round < 20000; round++)
        {
            var words = new uint[64];
            for (int j = 0; j < words.Length; j++) words[j] = RandomWord(rng);
            ulong pc = (ulong)rng.NextInt64(1L << 36) & ~3ul;
            if (BlockAt(words, 0, pc) is not { } block) continue;
            tally.Blocks++;
            if (Check([(pc, block)], tally) is { } why)
                Assert.Fail($"random block at {pc:x} [{string.Join(' ', words.Take(block.Length).Select(w => w.ToString("x8")))}]: {why}");
        }
        output.WriteLine(tally.ToString());
        Assert.True(tally.X64 > 1000 && tally.Arm64 > 1000, tally.ToString());
    }
}
