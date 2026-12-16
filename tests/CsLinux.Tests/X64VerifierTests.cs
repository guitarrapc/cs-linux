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

    /// <summary>rdx = the host address of the guest address in rax (the emitter's inline TLB lookup); to label miss on a miss.</summary>
    private static void Access(X64 a, int miss, bool write, int bytes = 8)
    {
        int h = write ? 16 : 0;
        a.Mov(R.Rcx, R.Rax);
        a.Shift(X64.Shr, R.Rcx, 12 - 5);
        a.AluImm(X64.And, R.Rcx, (L.TlbSets - 1) << 5, false);
        a.Lea(R.Rdx, new Mem(R.Rax, bytes - 1));
        a.Shift(X64.Shr, R.Rdx, 12);
        a.Alu(X64.Cmp, R.Rdx, new Mem(R.R15, L.Tlb + h, R.Rcx));
        a.J(CC.NE, miss);
        a.Load(R.Rdx, new Mem(R.R15, L.Tlb + h + 8, R.Rcx));
        a.Mov(R.Rcx, R.Rax, false);
        a.AluImm(X64.And, R.Rcx, 0xfff, false);
        a.Alu(X64.Add, R.Rdx, R.Rcx);
    }

    /// <summary>Guest x0 (rbx... the host register of guest x0) = [x1 + 8]; [x1] = x2; out to the exit.</summary>
    private static void Body(X64 a, Action<X64>? extra = null)
    {
        R x0 = NativeCode.Map[0], x1 = NativeCode.Map[1], x2 = NativeCode.Map[2];
        int miss = a.NewLabel(), miss2 = a.NewLabel(), hit = a.NewLabel(), hit2 = a.NewLabel(), done = a.NewLabel();
        foreach (byte b in NativeEmitter.GuardNop) a.Byte(b);
        a.AluImm(X64.Sub, R.R14, 3);
        a.Lea(R.Rax, new Mem(x1, 8));
        Access(a, miss, false);
        a.Bind(hit);
        a.Load(x0, new Mem(R.Rdx));
        a.Mov(R.Rax, x1);
        Access(a, miss2, true);
        a.Bind(hit2);
        a.Store(new Mem(R.Rdx), x2);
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

    [Fact]
    public void EmitterShapedCodePasses()
    {
        Assert.Null(Check(a => Body(a)));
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

    [Fact]
    public void BarriersForOtherCpusPass()
    {
        // NativeCode.Smp: DMB ISH and STLR (after the store) are an mfence.
        Assert.Null(Check(a => Body(a, b => b.Mfence())));
    }

    [Theory]
    [InlineData("writes the state register")]
    [InlineData("writes the budget register")]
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
    [InlineData("load through a Const base")]
    [InlineData("secret into the state")]
    public void BrokenCodeIsRefused(string rule)
    {
        R x0 = NativeCode.Map[0], x1 = NativeCode.Map[1];
        Action<X64> bad = rule switch
        {
            "writes the state register" => a => a.AluImm(X64.Add, R.R15, 8),
            "writes the budget register" => a => a.Mov(R.R14, x0),
            "load through a Public base" => a => a.Load(R.Rax, new Mem(x0)),
            "jump through a register" => a => a.JmpReg(x0),
            "secret into a guest register" => a => a.Load(x0, new Mem(R.R15, L.A64Exit)),
            "store through a read entry" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(R.Rax, x1);
                Access(a, miss, false);
                a.Store(new Mem(R.Rdx), x0);
                a.Bind(miss);
            },
            "guest memory displacement" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(R.Rax, x1);
                Access(a, miss, false);
                a.Load(x0, new Mem(R.Rdx, 64));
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
                a.Store(new Mem(R.Rdx), R.R15);
                a.Bind(miss);
            },
            "state store out of range" => a => a.Store(new Mem(R.R15, L.VRegs), x0),
            "link slot code not a code pointer" => a => { a.MovImm(R.Rcx, Slots); a.Store(new Mem(R.Rcx), x0); },
            "call to an address not a stub" => a => a.CallTo(0x7000_0600),
            "indexed access" => a => a.Load(x0, new Mem(R.R15, L.Tlb, x1)),
            // A link's cell other than the zero word, and a link site number not a constant.
            "load through a Const base" => a => { a.MovAbs(R.Rdx, ZeroCell + 8); a.Load(R.Rdx, new Mem(R.Rdx)); },
            "secret into the state" => a => { a.Load(R.Rcx, new Mem(R.R15, L.A64Exit)); a.Store(new Mem(R.R15, L.LinkSite), R.Rcx, 4); },
            _ => throw new ArgumentException(rule),
        };
        string? why = Check(a => Body(a, bad));
        Assert.NotNull(why);
        Assert.Contains(rule, why);
    }
}
