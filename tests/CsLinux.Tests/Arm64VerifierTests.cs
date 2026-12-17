using CsLinux.Jit.Block;
using Xunit;
using L = CsLinux.Jit.Block.StateLayout;

namespace CsLinux.Tests;

/// <summary>The arm64 machine code checker: code the emitter makes passes, code breaking a rule does not.</summary>
public class Arm64VerifierTests
{
    private const long Slots = 0x10000000, SlotsEnd = 0x10100000, Jump = 0x30000000, ZeroCell = 0x20000000;

    /// <summary>Why the checker refuses the code (null: it passes).</summary>
    private static string? Check(Action<Arm64> emit)
    {
        var a = new Arm64();
        emit(a);
        Assert.True(a.Resolve());
        return new Arm64Verifier(Slots, SlotsEnd, ZeroCell).Verify(a.Words, Jump);
    }

    /// <summary>x16 = the host address of the guest address in x17 (the emitter's inline TLB lookup); to out on a miss.</summary>
    private static void Access(Arm64 a, int @out, bool write)
    {
        int h = write ? 16 : 0;
        a.Ubfx(16, 17, 12, L.TlbBits);
        a.Add(16, 28, 16, 5);
        a.Ldr(10, 16, L.Tlb + h);
        a.Lsr(11, 17, 12);
        a.Eor(10, 10, 11);
        a.Cbnz(10, @out);
        a.Ldr(16, 16, L.Tlb + h + 8);
        a.Ubfx(10, 17, 0, 12);
        a.Add(16, 16, 10);
    }

    private static void Exit(Arm64 a)
    {
        a.Ldr(10, 28, L.A64Exit);
        a.Br(10);
    }

    /// <summary>Loads guest x0 from [x1 + 8], stores x2 at [x1], and exits (to label out on a miss).</summary>
    private static void Body(Arm64 a, Action<Arm64>? extra = null)
    {
        int miss = a.NewLabel();
        a.SubImm(27, 27, 3);
        a.Mov(17, 1);
        a.AddImm(17, 17, 8);
        Access(a, miss, false);
        a.Ldr(0, 16, 0);
        a.Mov(17, 1);
        Access(a, miss, true);
        a.Str(2, 16, 0);
        extra?.Invoke(a);
        a.MovImm(17, 0x400000);
        Exit(a);
        a.Bind(miss);
        a.MovImm(9, 1);
        a.Ldr(10, 28, L.A64Miss);
        a.Blr(10);
        a.MovImm(17, 0x400000);
        Exit(a);
    }

    [Fact]
    public void PagePlusOffsetPasses()
    {
        // The emitter's split access: the page in x16, the offset in x10, the miss stub returning
        // them apart; then a load and a store at [x16, x10].
        Assert.Null(Check(a =>
        {
            for (int w = 0; w < 2; w++)
            {
                int miss = a.NewLabel(), hit = a.NewLabel(), exit = a.NewLabel();
                int h = w * 16;
                a.Mov(17, 1);
                a.Ubfx(16, 17, 12, L.TlbBits);
                a.Add(16, 28, 16, 5);
                a.Ldr(10, 16, L.Tlb + h);
                a.Lsr(11, 17, 12);
                a.Eor(10, 10, 11);
                a.Cbnz(10, miss);
                a.Ldr(16, 16, L.Tlb + h + 8);
                a.Ubfx(10, 17, 0, 12);
                a.Bind(hit);
                if (w == 0) a.LdStReg(3, 1, 0, 16, 10);
                else a.LdStReg(2, 0, 2, 16, 10);
                a.LdStReg(4, 1, 3, 16, 10, true);
                int done = a.NewLabel();
                a.B(done);
                a.Bind(miss);
                a.MovImm(9, 8);
                a.Ldr(10, 28, w == 0 ? L.A64Miss : L.A64MissW);
                a.Blr(10);
                a.Cbz(16, exit);
                a.B(hit);
                a.Bind(exit);
                a.MovImm(17, 0x400000);
                Exit(a);
                a.Bind(done);
            }
            a.MovImm(17, 0x400000);
            Exit(a);
        }));
    }

    [Fact]
    public void BarriersForOtherCpusPass()
    {
        // NativeCode.Smp: DMB and DSB, and LDAR and STLR between barriers, are DMB ISH, ISHLD, ISHST.
        Assert.Null(Check(a => Body(a, b =>
        {
            b.Dmb(3);
            b.Dmb(1);
            b.Dmb(2);
        })));
        // Not the full system (DMB SY) or an ISB.
        Assert.NotNull(Check(a => Body(a, b => b.Emit(0xd5033fbf))));
        Assert.NotNull(Check(a => Body(a, b => b.Isb())));
    }

    [Fact]
    public void EmitterShapedCodePasses()
    {
        Assert.Null(Check(a => Body(a)));
        // Links and the jump cache.
        Assert.Null(Check(a =>
        {
            int unlinked = a.NewLabel(), exit = a.NewLabel();
            a.MovImm(16, Slots + 32);
            a.Ldr(10, 16, 8);
            a.Ldr(10, 10, 0);
            a.Ldr(9, 28, L.Gen);
            a.Eor(9, 9, 10);
            a.Cbnz(9, unlinked);
            a.Ldr(9, 16, 0);
            a.Br(9);
            a.Bind(unlinked);
            a.MovImm(17, 0x400000);
            a.Lsr(11, 17, 2);
            a.MovImm(9, L.JumpHash);
            a.Mul(11, 11, 9);
            a.Lsr(11, 11, 64 - L.JumpBits);
            a.MovImm(9, Jump);
            a.Add(11, 9, 11, 5);
            a.Ldr(9, 28, L.Epoch);
            a.Eor(9, 9, 17);
            a.Ldr(10, 11, 0);
            a.Eor(9, 9, 10);
            a.Cbnz(9, exit);
            a.Ldr(9, 11, 16);
            a.Ldr(9, 9, 0);
            a.Ldr(10, 28, L.Gen);
            a.Eor(9, 9, 10);
            a.Cbnz(9, exit);
            a.Ldr(9, 11, 8);
            a.Str(9, 16, 0);
            a.Ldr(10, 11, 16);
            a.Str(10, 16, 8);
            a.Br(9);
            a.Bind(exit);
            Exit(a);
        }));
        // V registers loaded from the state, used and stored back.
        Assert.Null(Check(a =>
        {
            a.Ldr(9, 28, L.VRegs);
            a.LdrQ(0, 9, 0);
            a.LdrQ(1, 9, 16);
            a.LdrQ(2, 9, 32);
            a.Emit(0x6e221c20); // eor v0.16b, v1.16b, v2.16b
            a.StrQ(0, 9, 0);
            a.MovImm(17, 0x400000);
            Exit(a);
        }));
    }

    /// <summary>
    /// A shared arena's exit: this CPU's link slot and jump cache past the state (x28), the slot
    /// linked from the jump cache entry of the pc, then through it.
    /// </summary>
    private static void SharedArenaExit(Arm64 a, long slotOffset = 64, long jumpOffset = 0)
    {
        int unlinked = a.NewLabel(), exit = a.NewLabel();
        a.MovImm(16, (ulong)(L.Slots + slotOffset));
        a.Add(16, 28, 16);
        a.Ldr(10, 16, 8);
        a.Ldr(10, 10, 0);
        a.Ldr(9, 28, L.Gen);
        a.Eor(9, 9, 10);
        a.Cbnz(9, unlinked);
        a.Ldr(9, 16, 0);
        a.Br(9);
        a.Bind(unlinked);
        a.MovImm(17, 0x400000);
        a.Lsr(11, 17, 2);
        a.MovImm(9, L.JumpHash);
        a.Mul(11, 11, 9);
        a.Lsr(11, 11, 64 - L.JumpBits);
        a.MovImm(9, (ulong)(L.XJump + jumpOffset));
        a.Add(9, 28, 9);
        a.Add(11, 9, 11, 5);
        a.Ldr(9, 28, L.Epoch);
        a.Eor(9, 9, 17);
        a.Ldr(10, 11, 0);
        a.Eor(9, 9, 10);
        a.Cbnz(9, exit);
        a.Ldr(9, 11, 16);
        a.Ldr(9, 9, 0);
        a.Ldr(10, 28, L.Gen);
        a.Eor(9, 9, 10);
        a.Cbnz(9, exit);
        a.Ldr(9, 11, 8);
        a.Str(9, 16, 0);
        a.Ldr(10, 11, 16);
        a.Str(10, 16, 8);
        a.Br(9);
        a.Bind(exit);
        Exit(a);
    }

    [Fact]
    public void SharedArenaFormsPass() => Assert.Null(Check(a => SharedArenaExit(a)));

    [Theory]
    [InlineData(65, 0)]
    [InlineData(L.SlotBytes - 32, 0)]
    [InlineData(64, 32)]
    public void SharedArenaOutsideItsFormsFails(long slotOffset, long jumpOffset)
        => Assert.NotNull(Check(a => SharedArenaExit(a, slotOffset, jumpOffset)));

    /// <summary>A direct link (NativeCode.Link writes a cell and a b over the zero word and the b to the chain).</summary>
    private static void DirectLink(Arm64 a, long cell, int site)
    {
        int toLink = a.NewLabel(), chain = a.NewLabel();
        a.MovFixed(16, (ulong)cell);
        a.Ldr(10, 16, 0);
        a.Ldr(9, 28, L.Gen);
        a.Eor(9, 9, 10);
        a.Cbnz(9, toLink);
        a.B(chain);
        a.Bind(toLink);
        a.MovImm(17, 0x400000);
        a.MovImm(9, (ulong)site);
        a.StrW(9, 28, L.LinkSite);
        Exit(a);
        a.Bind(chain);
        a.MovImm(17, 0x400000);
        Exit(a);
    }

    [Fact]
    public void DirectLinkPasses()
    {
        Assert.Null(Check(a => DirectLink(a, ZeroCell, 1)));
        // Only the zero word reads as a cell; the link site number is a constant.
        Assert.NotNull(Check(a => DirectLink(a, ZeroCell + 8, 1)));
        Assert.NotNull(Check(a => { a.Ldr(9, 28, 0); a.StrW(9, 28, L.LinkSite); a.MovImm(17, 0x400000); Exit(a); }));
        var w = new Arm64();
        w.MovFixed(16, 0x1234_5678_9abc_def0);
        Assert.Equal(new uint[] { 0xd29bde10, 0xf2b35790, 0xf2cacf10, 0xf2e24690 }, w.Words.ToArray());
    }

    /// <summary>
    /// The guest call form as Arm64Emitter makes it: a call (depth test, frame push at the BL's
    /// target, pop after it) to pc 0x400000 returning to 0x400004, and a return through the top frame.
    /// </summary>
    private static void CallForm(Arm64 a, string? breakIt = null)
    {
        int deep = a.NewLabel(), call = a.NewLabel(), go = a.NewLabel(), notTop = a.NewLabel();
        a.Emit(HostCall.LoadLimit);
        a.Emit(HostCall.ReadSp);
        a.Emit(HostCall.Room);
        a.Tbz(10, 63, go);
        a.B(deep);
        a.Bind(go);
        if (breakIt == "secret return pc") a.Ldr(9, 28, L.Tlb - 8);
        else a.MovFixed(9, 0x400004);
        a.Bl(call);
        a.Emit(HostCall.Pop);
        a.MovImm(17, 0x400004);
        // The return: the host's if the top frame's pc is the guest's.
        a.Emit(HostCall.LoadPc);
        a.Eor(9, 9, 17);
        a.Cbnz(9, notTop);
        if (breakIt != "ret without load") a.Emit(HostCall.LoadReturn);
        if (breakIt == "secret pc at ret") a.Ldr(17, 28, L.Tlb - 8);
        a.Ret();
        a.Bind(notTop);
        Exit(a);
        a.Bind(call);
        if (breakIt != "no push") a.Emit(HostCall.Push);
        a.Bind(deep);
        a.MovImm(17, 0x400000);
        Exit(a);
    }

    [Fact]
    public void HostCallPasses()
    {
        Assert.Null(Check(a => CallForm(a)));
        Assert.NotNull(Check(a => CallForm(a, "secret return pc")));
        Assert.NotNull(Check(a => CallForm(a, "ret without load")));
        Assert.NotNull(Check(a => CallForm(a, "secret pc at ret")));
        Assert.NotNull(Check(a => CallForm(a, "no push")));
        // sp and x30 only in the form's words.
        Assert.NotNull(Check(a => { a.Emit(HostCall.Push); a.MovImm(17, 0x400000); Exit(a); }));
        Assert.NotNull(Check(a => { a.MovImm(17, 0x400000); a.Emit(HostCall.Pop); Exit(a); }));
        Assert.NotNull(Check(a => { a.MovImm(17, 0x400000); a.Emit(HostCall.LoadReturn); Exit(a); }));
        Assert.NotNull(Check(a => { a.MovImm(17, 0x400000); a.Ret(); }));
        Assert.NotNull(Check(a => { a.StpPre(9, 30, 31, -32); a.MovImm(17, 0x400000); Exit(a); }));
        Assert.NotNull(Check(a => { a.AddImm(31, 31, 32); a.MovImm(17, 0x400000); Exit(a); }));
        // A branch to the pop, the push or the ret.
        Assert.NotNull(Check(a =>
        {
            int pop = a.NewLabel(), call = a.NewLabel();
            a.MovFixed(9, 0x400004);
            a.Cbz(0, pop);
            a.Bl(call);
            a.Bind(pop);
            a.Emit(HostCall.Pop);
            a.MovImm(17, 0x400004);
            Exit(a);
            a.Bind(call);
            a.Emit(HostCall.Push);
            a.MovImm(17, 0x400000);
            Exit(a);
        }));
        Assert.NotNull(Check(a =>
        {
            int push = a.NewLabel();
            a.MovFixed(9, 0x400004);
            a.B(push);
            a.Bind(push);
            a.Emit(HostCall.Push);
            a.MovImm(17, 0x400000);
            Exit(a);
        }));
        // A BL to anything but a frame push.
        Assert.NotNull(Check(a =>
        {
            int call = a.NewLabel();
            a.MovFixed(9, 0x400004);
            a.Bl(call);
            a.Emit(HostCall.Pop);
            a.MovImm(17, 0x400004);
            Exit(a);
            a.Bind(call);
            a.MovImm(17, 0x400000);
            Exit(a);
        }));
    }

    [Theory]
    [InlineData("writes the state register")]
    [InlineData("writes the budget register")]
    [InlineData("load through a Public base")]
    [InlineData("br to something not code")]
    [InlineData("secret into guest register x0")]
    [InlineData("store through a read entry")]
    [InlineData("guest memory displacement")]
    [InlineData("ADR or tagged add")]
    [InlineData("branch or system instruction not allowed")]
    [InlineData("x18")]
    [InlineData("exit with a secret pc")]
    [InlineData("reads a V register without guest data")]
    [InlineData("secret into guest memory")]
    [InlineData("state store out of range")]
    [InlineData("link slot code not a code pointer")]
    [InlineData("link slot cell not a cell")]
    [InlineData("branch out of the code")]
    [InlineData("register offset not a page plus an offset")]
    public void BrokenCodeIsRefused(string rule)
    {
        Action<Arm64> bad = rule switch
        {
            "writes the state register" => a => a.AddImm(28, 28, 8),
            "writes the budget register" => a => a.Mov(27, 0),
            "load through a Public base" => a => a.Ldr(3, 0, 0),
            "br to something not code" => a => a.Br(1),
            "secret into guest register x0" => a => a.Ldr(0, 28, L.Tlb - 8),
            "store through a read entry" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(17, 1);
                Access(a, miss, false);
                a.Str(2, 16, 0);
                a.Bind(miss);
            },
            "guest memory displacement" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(17, 1);
                Access(a, miss, false);
                a.Ldr(2, 16, 64);
                a.Bind(miss);
            },
            "ADR or tagged add" => a => a.Emit(0x10000000), // adr x0, .
            "branch or system instruction not allowed" => a => a.Emit(0xd4000001), // svc #0
            "x18" => a => a.Mov(3, 18),
            "exit with a secret pc" => a => { a.Mov(17, 28); Exit(a); },
            "reads a V register without guest data" => a => a.Emit(0x6e221c20),
            "secret into guest memory" => a =>
            {
                int miss = a.NewLabel();
                a.Mov(17, 1);
                Access(a, miss, true);
                a.Str(28, 16, 0);
                a.Bind(miss);
            },
            "state store out of range" => a => a.Str(0, 28, L.A64Exit),
            "link slot code not a code pointer" => a => { a.MovImm(16, Slots); a.Str(0, 16, 0); },
            "link slot cell not a cell" => a => { a.MovImm(16, Slots); a.Str(0, 16, 8); },
            "branch out of the code" => a => a.Emit(0x14000400), // b .+4096
            "register offset not a page plus an offset" => a =>
            {
                // A host address (the page plus the offset already) indexed again.
                int miss = a.NewLabel();
                a.Mov(17, 1);
                Access(a, miss, false);
                a.LdStReg(3, 1, 3, 16, 10);
                a.Bind(miss);
            },
            _ => throw new ArgumentException(rule),
        };
        string? why = Check(a => Body(a, bad));
        Assert.NotNull(why);
        Assert.Contains(rule, why);
    }
}
