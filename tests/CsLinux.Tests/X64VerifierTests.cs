using CsLinux.Jit.Block;
using Xunit;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Tests;

/// <summary>The x64 machine code checker: code shaped like the emitter's passes, code breaking a rule does not.</summary>
public class X64VerifierTests
{
    private const long Slots = 0x10000000, SlotsEnd = 0x10100000, Jump = 0x30000000, ZeroCell = 0x20000000;
    private static readonly X64Verifier.Stubs s_stubs = new(Exit: 0x7000_0000, Stale: 0x7000_0100, Flags: 0x7000_0200, Helper: 0x7000_0300, MissRead: 0x7000_0400, MissWrite: 0x7000_0500);

    private static string? Check(Action<X64> emit)
    {
        var a = new X64();
        emit(a);
        a.Resolve();
        return new X64Verifier(Slots, SlotsEnd, ZeroCell).Verify(a.Code, a.Absolutes, s_stubs, Jump);
    }

    /// <summary>rdx = the host address of the guest page of the address in rax, rcx the offset in it (the emitter's inline TLB lookup); to label miss on a miss.</summary>
    private static void Access(X64 a, int miss, bool write, int bytes = 8, bool bmi2 = false)
    {
        int h = write ? 16 : 0;
        if (bmi2)
        {
            a.Rorx(R.Rcx, R.Rax, 12 - 5);
        }
        else
        {
            a.Mov(R.Rcx, R.Rax);
            a.Shift(X64.Shr, R.Rcx, 12 - 5);
        }
        a.AluImm(X64.And, R.Rcx, (L.TlbSets - 1) << 5, false);
        a.Lea(R.Rdx, new Mem(R.Rax, bytes - 1));
        a.Shift(X64.Shr, R.Rdx, 12);
        a.Alu(X64.Cmp, R.Rdx, new Mem(R.R15, L.Tlb + h, R.Rcx));
        a.J(CC.NE, miss);
        a.Load(R.Rdx, new Mem(R.R15, L.Tlb + h + 8, R.Rcx));
        a.Mov(R.Rcx, R.Rax, false);
        a.AluImm(X64.And, R.Rcx, 0xfff, false);
    }

    /// <summary>Guest x0 (rbx... the host register of guest x0) = [x1 + 8]; [x1] = x2; out to the exit. fold: the page and offset added first.</summary>
    private static void Body(X64 a, Action<X64>? extra = null, bool fold = false, bool bmi2 = false)
    {
        R x0 = NativeCode.Map[0], x1 = NativeCode.Map[1], x2 = NativeCode.Map[2];
        int miss = a.NewLabel(), miss2 = a.NewLabel(), hit = a.NewLabel(), hit2 = a.NewLabel(), done = a.NewLabel();
        foreach (byte b in NativeEmitter.GuardNop) a.Byte(b);
        a.AluImm(X64.Sub, new Mem(R.R15, L.Budget), 3);
        a.Lea(R.Rax, new Mem(x1, 8));
        Access(a, miss, false, bmi2: bmi2);
        a.Bind(hit);
        if (fold) a.Alu(X64.Add, R.Rdx, R.Rcx);
        a.Load(x0, fold ? new Mem(R.Rdx) : new Mem(R.Rdx, 0, R.Rcx));
        a.Mov(R.Rax, x1);
        Access(a, miss2, true, bmi2: bmi2);
        a.Bind(hit2);
        if (fold) a.Alu(X64.Add, R.Rdx, R.Rcx);
        a.Store(fold ? new Mem(R.Rdx) : new Mem(R.Rdx, 0, R.Rcx), x2);
        extra?.Invoke(a);
        a.Bind(done);
        a.MovImm(R.Rax, 0x400000);
        a.JmpTo(s_stubs.Exit);
        a.Bind(miss);
        a.MovImm(R.R11, 8);
        a.CallTo(s_stubs.MissRead);
        a.Test(R.Rdx, R.Rdx);
        a.J(CC.E, done);
        a.Jmp(hit);
        a.Bind(miss2);
        a.MovImm(R.R11, 8 | 1 << 16);
        a.CallTo(s_stubs.MissWrite);
        a.Test(R.Rdx, R.Rdx);
        a.J(CC.E, done);
        a.Jmp(hit2);
    }

    /// <summary>
    /// The look-up stubs that go to a recorded exit instead of returning without a page: each call
    /// needs its exit, on an instruction the checker saw, and is checked as a jump there.
    /// </summary>
    [Fact]
    public void LookupCallsNeedTheirExits()
    {
        const long Lookups = 0x7000_1000;
        var stubs = s_stubs with { Lookups = Lookups };
        // Eight bytes at rax: read (4) or write (5), going to the exit; 0, returning.
        long At(int form) => Lookups + NativeCode.LookupStride * (NativeCode.LookupForms * NativeCode.LookupSizes.IndexOf(8) + form);
        string? Run(int form, bool store, Func<int, int, int, (int, int)[]> fails, Action<X64>? atExit = null)
        {
            var a = new X64();
            a.Mov(R.Rax, NativeCode.Map[1]);
            a.CallTo(At(form));
            int call = a.Length - 4;
            if (store) a.Store(new Mem(R.Rdx, 0, R.Rcx), NativeCode.Map[2]);
            else a.Load(NativeCode.Map[0], new Mem(R.Rdx, 0, R.Rcx));
            a.MovImm(R.Rax, 0x400000);
            a.JmpTo(s_stubs.Exit);
            int exit = a.Length;
            atExit?.Invoke(a);
            a.MovImm(R.Rax, 0x400004);
            a.JmpTo(s_stubs.Exit);
            a.Resolve();
            return new X64Verifier(Slots, SlotsEnd, ZeroCell).Verify(a.Code, a.Absolutes, stubs, Jump, fails(call, exit, a.Length));
        }
        Assert.Null(Run(4, false, (c, e, _) => [(c, e)]));
        Assert.Null(Run(5, true, (c, e, _) => [(c, e)]));
        // A read's page takes no store.
        Assert.NotNull(Run(4, true, (c, e, _) => [(c, e)]));
        // No exit, one for another place, two, one into an instruction, outside the code, or for a stub that returns.
        Assert.Contains("without its exit", Run(4, false, (_, _, _) => []));
        Assert.Contains("without its exit", Run(4, false, (c, e, _) => [(c + 1, e)]));
        Assert.Contains("without its exit", Run(4, false, (c, _, _) => [(c, -1)]));
        Assert.Contains("no look-up call", Run(4, false, (c, e, _) => [(c, e), (c, e)]));
        Assert.Contains("jump into no instruction", Run(4, false, (c, e, _) => [(c, e + 1)]));
        Assert.Contains("jump into no instruction", Run(4, false, (c, _, n) => [(c, n)]));
        Assert.Contains("no look-up call", Run(0, false, (c, e, _) => [(c, e)]));
        // At the exit neither the page nor the offset is there to use, and the exit's code is checked.
        Assert.NotNull(Run(4, false, (c, e, _) => [(c, e)], a => a.Load(NativeCode.Map[0], new Mem(R.Rdx))));
        Assert.NotNull(Run(4, false, (c, e, _) => [(c, e)], a => a.Mov(NativeCode.Map[0], R.Rdx)));
        Assert.NotNull(Run(4, false, (c, e, _) => [(c, e)], a => a.Mov(NativeCode.Map[0], R.Rcx)));
    }

    [Fact]
    public void EmitterShapedCodePasses()
    {
        Assert.Null(Check(a => Body(a)));
        Assert.Null(Check(a => Body(a, fold: true)));
        Assert.Null(Check(a => Body(a, bmi2: true)));
        // rorx's encodings: into each scratch register from each register, both widths; between guest registers.
        foreach (R d in (R[])[R.Rax, R.Rcx, R.Rdx, R.R11])
            for (int r = 0; r < 16; r++)
                if (r != 4)
                    Assert.Null(Check(a => { a.Rorx(d, (R)r, 9); a.Rorx(d, (R)r, 3, false); a.MovImm(R.Rax, 1); a.JmpTo(s_stubs.Exit); }));
        Assert.Null(Check(a => { a.Rorx(NativeCode.Map[0], NativeCode.Map[1], 9); a.Rorx(NativeCode.Map[30], NativeCode.Map[19], 60); a.MovImm(R.Rax, 1); a.JmpTo(s_stubs.Exit); }));
        // A link slot and the jump cache.
        Assert.Null(Check(a =>
        {
            int unlinked = a.NewLabel();
            a.MovImm(R.Rcx, Slots + 32);
            a.Load(R.Rdx, new Mem(R.Rcx, 8));
            a.Load(R.Rdx, new Mem(R.Rdx));
            a.Alu(X64.Cmp, R.Rdx, new Mem(R.R15, L.Gen));
            a.J(CC.NE, unlinked);
            a.JmpMem(new Mem(R.Rcx));
            a.Bind(unlinked);
            a.MovImm(R.Rax, 0x400000);
            a.Mov(R.R11, R.Rax);
            a.Shift(X64.Shr, R.R11, 2);
            a.MovImm(R.Rdx, L.JumpHash);
            a.Imul(R.R11, R.Rdx);
            a.Shift(X64.Shr, R.R11, 64 - L.JumpBits);
            a.Shift(X64.Shl, R.R11, 5, false);
            a.MovImm(R.Rdx, Jump);
            a.Alu(X64.Add, R.R11, R.Rdx);
            a.Mov(R.Rdx, R.Rax);
            a.Alu(X64.Xor, R.Rdx, new Mem(R.R15, L.Epoch));
            a.Alu(X64.Cmp, R.Rdx, new Mem(R.R11));
            a.JTo(CC.NE, s_stubs.Exit);
            a.Load(R.Rdx, new Mem(R.R11, 8));
            a.Store(new Mem(R.Rcx), R.Rdx);
            a.Load(R.Rdx, new Mem(R.R11, 16));
            a.Store(new Mem(R.Rcx, 8), R.Rdx);
            a.JmpMem(new Mem(R.Rcx));
        }));
        // A direct link, not made yet (NativeCode.Link).
        Assert.Null(Check(a =>
        {
            int unlinked = a.NewLabel();
            a.MovAbs(R.Rdx, ZeroCell);
            a.Load(R.Rdx, new Mem(R.Rdx));
            a.Alu(X64.Cmp, R.Rdx, new Mem(R.R15, L.Gen));
            a.J(CC.NE, unlinked);
            a.Jmp(unlinked);
            a.Bind(unlinked);
            a.MovImm(R.Rax, 0x400000);
            a.StoreImm(new Mem(R.R15, L.LinkSite), 7, 4);
            a.JmpTo(s_stubs.Exit);
        }));
    }

    /// <summary>
    /// A shared arena's exits (NativeCode.RelForm): this CPU's link slot and jump cache entry
    /// past the state, a slot linked from the jump cache entry, then through it.
    /// </summary>
    private static void SharedArenaExit(X64 a, int slotOffset = 64, int entryOffset = 32 * 5)
    {
        int unlinked = a.NewLabel();
        a.Lea(R.Rcx, new Mem(R.R15, L.Slots + slotOffset));
        a.Load(R.Rdx, new Mem(R.Rcx, 8));
        a.Load(R.Rdx, new Mem(R.Rdx));
        a.Alu(X64.Cmp, R.Rdx, new Mem(R.R15, L.Gen));
        a.J(CC.NE, unlinked);
        a.JmpMem(new Mem(R.Rcx));
        a.Bind(unlinked);
        a.MovImm(R.Rax, 0x400100);
        a.Lea(R.R11, new Mem(R.R15, L.XJump + entryOffset));
        a.Load(R.Rdx, new Mem(R.R11, 8));
        a.Store(new Mem(R.Rcx), R.Rdx);
        a.Load(R.Rdx, new Mem(R.R11, 16));
        a.Store(new Mem(R.Rcx, 8), R.Rdx);
        a.JmpMem(new Mem(R.R11, 8));
    }

    [Fact]
    public void SharedArenaFormsPass() => Assert.Null(Check(a => Body(a, a => SharedArenaExit(a))));

    [Theory]
    [InlineData(65, 32, "lea of the CPU's tables")]
    [InlineData(64, 33, "lea of the CPU's tables")]
    [InlineData(L.SlotBytes, 32, "lea of the CPU's tables")]
    public void SharedArenaOutsideItsFormsFails(int slotOffset, int entryOffset, string rule)
    {
        string? why = Check(a => Body(a, a => SharedArenaExit(a, slotOffset, entryOffset)));
        Assert.NotNull(why);
        Assert.Contains(rule, why);
    }

    [Fact]
    public void BarriersForOtherCpusPass()
    {
        // NativeCode.Smp: DMB ISH and STLR (after the store) are an mfence.
        Assert.Null(Check(a => Body(a, b => b.Mfence())));
    }

    [Theory]
    [InlineData("writes the state register")]
    [InlineData("load through a Public base")]
    [InlineData("jump through a register")]
    [InlineData("secret into a guest register")]
    [InlineData("store through a read entry")]
    [InlineData("guest memory displacement")]
    [InlineData("rip-relative access")]
    [InlineData("undecoded")]
    [InlineData("rsp")]
    [InlineData("exit with a secret pc")]
    [InlineData("secret into guest memory")]
    [InlineData("state store out of range")]
    [InlineData("link slot code not a code pointer")]
    [InlineData("call to an address not a stub")]
    [InlineData("indexed access")]
    [InlineData("miss stub with a secret address")]
    [InlineData("page plus more than an offset")]
    [InlineData("load through a Const base")]
    [InlineData("secret into the state")]
    public void BrokenCodeIsRefused(string rule)
    {
        R x0 = NativeCode.Map[0], x1 = NativeCode.Map[1];
        Action<X64> bad = rule switch
        {
            "writes the state register" => a => a.AluImm(X64.Add, R.R15, 8),
            "load through a Public base" => a => a.Load(R.Rax, new Mem(x0)),
            "jump through a register" => a => a.JmpReg(x0),
            "secret into a guest register" => a => a.Load(x0, new Mem(R.R15, L.A64Exit)),
            "store through a read entry" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(R.Rax, x1);
                Access(a, miss, false);
                a.Store(new Mem(R.Rdx, 0, R.Rcx), x0);
                a.Bind(miss);
            },
            "guest memory displacement" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(R.Rax, x1);
                Access(a, miss, false);
                a.Load(x0, new Mem(R.Rdx, 64, R.Rcx));
                a.Bind(miss);
            },
            "rip-relative access" => a => { a.Byte(0x48); a.Byte(0x8b); a.Byte(0x05); a.Byte(0); a.Byte(0); a.Byte(0); a.Byte(0); },
            "undecoded" => a => { a.Byte(0x0f); a.Byte(0x05); }, // syscall
            "rsp" => a => a.Mov(x0, R.Rsp),
            "exit with a secret pc" => a => { a.Mov(R.Rax, R.R15); a.JmpTo(s_stubs.Exit); },
            "secret into guest memory" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(R.Rax, x1);
                Access(a, miss, true);
                a.Store(new Mem(R.Rdx, 0, R.Rcx), R.R15);
                a.Bind(miss);
            },
            "state store out of range" => a => a.Store(new Mem(R.R15, L.VRegs), x0),
            "link slot code not a code pointer" => a => { a.MovImm(R.Rcx, Slots); a.Store(new Mem(R.Rcx), x0); },
            "call to an address not a stub" => a => a.CallTo(0x7000_0600),
            // The miss stub finds its set from rax: a host address there would index the TLB.
            "miss stub with a secret address" => a => { a.Mov(R.Rax, R.R15); a.Mov(R.Rdx, x1); a.MovImm(R.R11, 8); a.CallTo(s_stubs.MissRead); },
            "indexed access" => a => a.Load(x0, new Mem(R.R15, L.Tlb, x1)),
            // A page plus more than its offset: the guest address, not the offset in the page.
            "page plus more than an offset" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(R.Rax, x1);
                Access(a, miss, false);
                a.Load(x0, new Mem(R.Rdx, 0, R.Rax));
                a.Bind(miss);
            },
            // A link's cell other than the zero word, and a link site number not a constant.
            "load through a Const base" => a => { a.MovAbs(R.Rdx, ZeroCell + 8); a.Load(R.Rdx, new Mem(R.Rdx)); },
            "secret into the state" => a => { a.Load(R.Rcx, new Mem(R.R15, L.A64Exit)); a.Store(new Mem(R.R15, L.LinkSite), R.Rcx, 4); },
            _ => throw new ArgumentException(rule),
        };
        string? why = Check(a => Body(a, bad));
        Assert.NotNull(why);
        Assert.Contains(rule, why);
    }

    [Fact]
    public void ComparingARegisterWithItselfTellsNothing()
    {
        // The emitter's "always" condition (AL/NV) is cmp rax, rax, also where rax holds the host's
        // value at a region's start: the flags are the same whatever it holds.
        R x0 = NativeCode.Map[0], x1 = NativeCode.Map[1];
        Assert.Null(Check(a => Body(a, a =>
        {
            a.Load(R.Rax, new Mem(R.R15, L.A64Exit));
            a.Alu(X64.Cmp, R.Rax, R.Rax);
            a.Cmov(CC.E, x0, x1);
        })));
        string? why = Check(a => Body(a, a =>
        {
            a.Load(R.Rax, new Mem(R.R15, L.A64Exit));
            a.Alu(X64.Cmp, R.Rax, R.Rcx);
            a.Cmov(CC.E, x0, x1);
        }));
        Assert.NotNull(why);
        Assert.Contains("secret", why);
    }

    [Fact]
    public void RorxKeepsSecretsAndOnlyItsForm()
    {
        // A secret rotated is still a secret.
        Assert.Contains("secret into a guest register", Check(a => Body(a, a => { a.Load(R.Rcx, new Mem(R.R15, L.A64Exit)); a.Rorx(NativeCode.Map[0], R.Rcx, 7); })));
        // Not a memory operand, nor another VEX instruction (shrx).
        Assert.Contains("undecoded", Check(a => { foreach (byte b in (byte[])[0xc4, 0xe3, 0xfb, 0xf0, 0x08, 0x07]) a.Byte(b); }));
        Assert.Contains("undecoded", Check(a => { foreach (byte b in (byte[])[0xc4, 0xe2, 0xfb, 0xf7, 0xc8]) a.Byte(b); }));
    }

    [Fact]
    public void FmaKeepsSecretsAndOnlyItsForm()
    {
        // vfmadd231sd and its kin, from public registers and to a V register.
        for (int op = 0xb8; op <= 0xbf; op++)
            foreach (bool dbl in (bool[])[false, true])
                Assert.Null(Check(a => Body(a, a => SimdForm(a, a => a.Fma(op, 0, 1, 2, dbl)))));
        // A secret in any of the three is one in the result.
        for (int k = 0; k < 3; k++)
        {
            var r = (int[])[0, 1, 2];
            r[k] = 4;
            Assert.Contains("secret into a guest register", Check(a => Body(a, a => SimdForm(a, a =>
            {
                a.Load(R.Rdx, new Mem(R.R15, L.A64Exit));
                a.MovqToXmm(4, R.Rdx);
                a.Fma(0xb9, r[0], r[1], r[2], true);
                a.MovqFromXmm(NativeCode.Map[0], r[0]);
            }))) ?? "");
        }
        // Not from memory (vfmadd231sd xmm0, xmm1, [rcx]), nor 256 bits wide, nor the legacy opcode.
        foreach (byte[] code in (byte[][])[[0xc4, 0xe2, 0xf1, 0xb9, 0x01], [0xc4, 0xe2, 0xf5, 0xb8, 0xc2], [0x66, 0x0f, 0x38, 0xb8, 0xc1]])
            Assert.Contains("undecoded", Check(a => { foreach (byte b in code) a.Byte(b); }));
    }

    /// <summary>A vector op as NativeEmitter.SimdNative writes it: V registers through [VRegs], a constant through rax, a lane out to a guest register.</summary>
    private static void SimdForm(X64 a, Action<X64>? extra = null)
    {
        a.Load(R.Rcx, new Mem(R.R15, L.VRegs));
        a.Sse(0xf3, 0, new Mem(R.Rcx, 16), 0x6f);
        a.Sse(0xf3, 1, new Mem(R.Rcx, 32), 0x6f);
        a.MovImm(R.Rax, 0x0706050403020100);
        a.MovqToXmm(2, R.Rax);
        a.Sse(0x66, 2, 2, 0x6c);           // punpcklqdq
        a.Sse(0x66, 0, 2, 0x38, 0x00);     // pshufb
        a.Sse(0x66, 0, 1, 0xfc);           // paddb
        a.Sse(0x66, 3, 3, 0xef);           // pxor (zero)
        a.Sse(0x66, 0, 3, 0xf6);           // psadbw
        a.Sse(0xf2, 0, 1, 0x59);           // mulsd
        a.Sse(0xf3, 0, 1, 0x58);           // addss
        a.Sse(0xf3, 0, 0, 0x7e);           // movq (clear the high half)
        extra?.Invoke(a);
        a.Sse(0xf3, 0, new Mem(R.Rcx, 48), 0x7f);
        a.MovqFromXmm(NativeCode.Map[0], 0);
    }

    [Fact]
    public void SimdFormsPass() => Assert.Null(Check(a => Body(a, a => SimdForm(a))));

    [Fact]
    public void FpCompareAndConvertFormsPass() => Assert.Null(Check(a => Body(a, a => SimdForm(a, a =>
    {
        a.Sse(0xf3, 1, new Mem(R.Rcx, 64), 0x7e);             // movq xmm1, [V4]
        a.SseWide(0x66, 0, 1, false, 0x2e);                   // ucomisd
        a.Set(CC.B, R.Rax);
        a.Movzx8(R.Rax, R.Rax);
        a.Lea(R.Rax, new Mem(R.Rax, 1, R.Rax, 2), false);
        a.Shift(X64.Shl, R.Rax, 29, false);
        a.SseWide(0xf2, (int)R.Rax, 0, true, 0x2c);           // cvttsd2si rax, xmm0
        a.SseWide(0xf3, 1, (int)NativeCode.Map[1], true, 0x2a); // cvtsi2ss xmm1, a guest register
        a.SseWide(0xf2, 0, (int)R.Rax, false, 0x2a);          // cvtsi2sd xmm0, eax
    }))));

    [Fact]
    public void VectorFpFormsPass() => Assert.Null(Check(a => Body(a, a => SimdForm(a, a =>
    {
        a.Sse(0x66, 5, 0, 0x6f);                      // movdqa xmm5, xmm0
        a.SseWide(0x66, 5, 1, false, 0xc2);           // cmpunordpd xmm5, xmm1
        a.Byte(3);
        a.SseWide(0x66, (int)R.Rax, 5, false, 0x50);  // movmskpd eax, xmm5
        a.TestImm(R.Rax, 3, false);
        a.Sse(0x66, 2, 1, 0x6f);
        a.SseWide(0x66, 2, 0, false, 0x5d);           // minpd
        a.SseWide(0, 0, 1, false, 0x58);              // addps
        a.SseWide(0, 0, 1, false, 0xc6);              // shufps
        a.Byte(0x88);
        a.Sse(0xf3, 2, 1, 0x5b);                      // cvttps2dq
        a.SseWide(0, 2, 1, false, 0x5b);              // cvtdq2ps
        a.Sse(0x66, 0, 1, 0x3a, 0x09);                // roundpd
        a.Byte(9);
        a.Sse(0xf2, 0, 1, 0x5a);                      // cvtsd2ss
        a.Sse(0xf2, 0, 1, 0x5f);                      // maxsd
        a.Sse(0x66, 0, 2, 0xeb);                      // por
        a.Sse(0x66, 0, 1, 0xf5);                      // pmaddwd
        a.Sse(0x66, 0, 1, 0x38, 0x02);                // phaddd
        a.Sse(0x66, 0, 1, 0x38, 0x04);                // pmaddubsw
        a.Sse(0x66, 0, 1, 0x38, 0x1e);                // pabsd
        a.Sse(0x66, 0, 1, 0xf3);                      // psllq xmm, xmm
        a.Sse(0x66, 0, 1, 0xd3);                      // psrlq xmm, xmm
        foreach (byte b in (byte[])[0x0f, 0x38, 0xcb, 0xe3]) a.Byte(b); // sha256rnds2 xmm4, xmm3
        foreach (byte b in (byte[])[0x0f, 0x38, 0xcc, 0xc1]) a.Byte(b); // sha256msg1 xmm0, xmm1
        foreach (byte b in (byte[])[0x0f, 0x38, 0xcd, 0xc2]) a.Byte(b); // sha256msg2 xmm0, xmm2
    }))));

    [Fact]
    public void ASecretConvertedIntoAVRegisterFails()
    {
        string? why = Check(a => Body(a, a => SimdForm(a, a =>
        {
            a.Load(R.Rdx, new Mem(R.R15, L.A64Exit));
            a.SseWide(0xf2, 0, (int)R.Rdx, true, 0x2a);
        })));
        Assert.NotNull(why);
        Assert.Contains("secret", why);
    }

    [Theory]
    [InlineData("secret into a V register")]
    [InlineData("SSE operand in memory")]
    [InlineData("SSE prefix")]
    [InlineData("undecoded")]
    [InlineData("F2 prefix")]
    public void SimdOutsideItsFormsFails(string rule)
    {
        Action<X64> bad = rule switch
        {
            // A secret (a stub's address) through an XMM register, mixed into a lane stored back.
            "secret into a V register" => a => { a.Load(R.Rdx, new Mem(R.R15, L.A64Exit)); a.MovqToXmm(4, R.Rdx); a.Sse(0x66, 0, 4, 0xfc); },
            "SSE operand in memory" => a => a.Sse(0x66, 0, new Mem(R.Rcx, 16), 0x38, 0x00),
            "SSE prefix" => a => a.Sse(0xf3, 0, 1, 0xfc),
            "undecoded" => a => a.Sse(0x66, 0, 1, 0x54), // andpd: not in the decoder's subset
            "F2 prefix" => a => a.Sse(0xf2, 0, 1, 0xfc), // F2 on anything but the scalar arithmetic
            _ => throw new ArgumentException(rule),
        };
        string? why = Check(a => Body(a, a => SimdForm(a, bad)));
        Assert.NotNull(why);
        Assert.Contains(rule, why);
    }

    /// <summary>A guest call as NativeEmitter.CallOut writes it: returning to ret, out to the exit.</summary>
    private static void CallForm(X64 a, ulong ret = 0x400004, Action<X64>? setRet = null, int? cont = null)
    {
        int deep = a.NewLabel(), call = a.NewLabel();
        a.Alu(X64.Cmp, R.Rsp, new Mem(R.R15, L.HostLimit));
        a.J(CC.BE, deep);
        if (setRet != null) setRet(a);
        else a.MovImm(R.Rcx, ret);
        a.Push(R.Rcx);
        a.Call(call);
        if (cont is int c) a.Bind(c);
        a.Lea(R.Rsp, new Mem(R.Rsp, 8));
        a.MovImm(R.Rax, ret);
        a.JmpTo(s_stubs.Exit);
        a.Bind(call);
        a.Bind(deep);
        a.MovImm(R.Rax, 0x500000);
        a.JmpTo(s_stubs.Exit);
    }

    /// <summary>A guest return to the pc in rax as the emitter writes it: the host's if the top frame is for it, else out.</summary>
    private static void RetForm(X64 a)
    {
        int other = a.NewLabel();
        a.Alu(X64.Cmp, R.Rax, new Mem(R.Rsp, 8));
        a.J(CC.NE, other);
        a.Ret();
        a.Bind(other);
        a.JmpTo(s_stubs.Exit);
    }

    [Fact]
    public void HostStackFormsPass()
    {
        Assert.Null(Check(a => CallForm(a)));
        Assert.Null(Check(a => CallForm(a, 0xffff_8000_1234_5678)));
        Assert.Null(Check(a => CallForm(a, 0xffff_ffff_8000_0000)));
        Assert.Null(Check(a => { a.Mov(R.Rax, NativeCode.Map[1]); RetForm(a); }));
    }

    [Theory]
    [InlineData("push")]
    [InlineData("ret")]
    [InlineData("call")]
    [InlineData("pop")]
    [InlineData("no limit")]
    [InlineData("into the call")]
    [InlineData("into the return")]
    [InlineData("not a return address set")]
    [InlineData("secret return pc")]
    [InlineData("16-bit push")]
    public void HostStackOutsideItsFormsFails(string rule)
    {
        R x1 = NativeCode.Map[1];
        Action<X64> bad = rule switch
        {
            "push" => a => { a.MovImm(R.Rcx, 1); a.Push(R.Rcx); },
            "ret" => a => { a.Mov(R.Rax, x1); a.Ret(); },
            "call" => a => { int l = a.NewLabel(); a.Call(l); a.Bind(l); a.MovImm(R.Rax, 1); a.JmpTo(s_stubs.Exit); },
            "pop" => a => a.Lea(R.Rsp, new Mem(R.Rsp, 8)),
            "no limit" => a => { int l = a.NewLabel(); a.MovImm(R.Rcx, 0x400004); a.Push(R.Rcx); a.Call(l); a.Lea(R.Rsp, new Mem(R.Rsp, 8)); a.Bind(l); a.MovImm(R.Rax, 1); a.JmpTo(s_stubs.Exit); },
            // A jump past the limit's check, and one to the code after the call (no frame for it).
            "into the call" => a => { int l = a.NewLabel(); a.J(CC.E, l); CallForm(a, setRet: x => { x.MovImm(R.Rcx, 0x400004); x.Bind(l); }); },
            "into the return" => a => { int l = a.NewLabel(); a.Mov(R.Rax, x1); a.J(CC.E, l); int other = a.NewLabel(); a.Alu(X64.Cmp, R.Rax, new Mem(R.Rsp, 8)); a.J(CC.NE, other); a.Bind(l); a.Ret(); a.Bind(other); a.JmpTo(s_stubs.Exit); },
            "not a return address set" => a => CallForm(a, setRet: x => x.Load(R.Rcx, new Mem(R.R15, L.A64Exit))),
            "secret return pc" => a => { a.Load(R.Rax, new Mem(R.R15, L.A64Exit)); RetForm(a); },
            "16-bit push" => a => CallForm(a, setRet: x => { x.MovImm(R.Rcx, 0x400004); x.Byte(0x66); }),
            _ => throw new ArgumentException(rule),
        };
        string? why = Check(bad);
        Assert.NotNull(why);
        Assert.Contains(rule switch
        {
            "not a return address set" or "secret return pc" => rule,
            "pop" => "rsp",
            _ => "host stack outside a call or return",
        }, why);
        // And into code after a call, with no frame for it.
        if (rule == "into the call")
        {
            int cont = 0;
            Assert.Contains("host stack outside a call or return", Check(a => { cont = a.NewLabel(); a.J(CC.E, cont); CallForm(a, cont: cont); }));
        }
    }
}
