using CsLinux.Jit.Block;
using Xunit;

namespace CsLinux.Tests;

/// <summary>The arm64 assembler's encodings, against an assembler's (clang --target=aarch64).</summary>
public class Arm64Tests
{
    private static unsafe string Words(Action<Arm64> emit)
    {
        var a = new Arm64();
        emit(a);
        Assert.True(a.Resolve());
        var buf = new uint[a.Count];
        fixed (uint* p = buf) a.CopyTo((byte*)p);
        return string.Join(" ", buf.Select(w => w.ToString("x8")));
    }

    [Fact]
    public void EorShifted()
    {
        // eor x10, x10, x11, lsr #12; eor x10, x10, x17, lsr #12
        Assert.Equal("ca4b314a ca51314a", Words(a =>
        {
            a.EorLsr(10, 10, 11, 12);
            a.EorLsr(10, 10, 17, 12);
        }));
    }

    [Fact]
    public void Encodings()
    {
        string got = Words(a =>
        {
            a.MovImm(3, 0x56781234);
            a.MovImm(4, ulong.MaxValue);
            a.MovImm(5, ~0x12340000UL);
            a.AddImm(1, 31, 16);
            a.SubImm(2, 3, 0x5000);
            a.Add(1, 2, 3, 5);
            a.AddExt(17, 14, 9, 6, 3);
            a.Eor(9, 9, 10);
            a.Bic(17, 9, 10);
            a.Mul(11, 11, 9);
            a.Lsr(9, 27, 63);
            a.Lsl(17, 17, 6);
            a.Ubfx(16, 17, 12, 12);
            a.Ldr(10, 16, 1040);
            a.StrW(9, 28, 280);
            a.LdStReg(0, 3, 3, 16, 17);
            a.LdStReg(2, 2, 3, 16, 17);
            a.StrQ(16, 9, 512);
            a.LdrQ(16, 9, 512);
            a.LdStReg(3, 1, 16, 16, 17, true);
            a.LdStReg(2, 0, 16, 16, 17, true);
            a.LdStReg(4, 1, 16, 16, 17, true);
            a.StpPre(29, 30, 31, -16);
            a.LdpPost(29, 30, 31, 16);
            a.StpPre(8, 9, 31, -16, true);
            a.LdpPost(8, 9, 31, 16, true);
            a.Stp(31, 31, 16, 48);
            a.Ldaxr(2, 9, 16);
            a.Stlxr(3, 9, 11, 16);
            a.Ldaxr(0, 9, 16);
            a.MrsNzcv(9);
            a.MsrNzcv(9);
            a.MrsCtr(9);
            a.DcCvau(12);
            a.IcIvau(12);
            int l = a.NewLabel();
            a.Bind(l);
            a.Cbnz(9, l, false);
            int m = a.NewLabel();
            a.Bind(m);
            a.Tbnz(27, 63, m);
            a.LdSt(1, 1, 3, 16, 8);
            a.Mov(0, 17);
            a.Mov(2, 9, false);
        });
        Assert.Equal(
            "d2824683 f2aacf03 92800004 92a24685 910043e1 d1401462 8b031441 8b29cdd1 ca0a0129 8a2a0131 9b097d6b d37fff69 d37ae631 d34c5e30 f9420a0a b9011b89 38f16a03 b8b16a03 3d808130 3dc08130 fc716a10 bc316a10 3cf16a10 a9bf7bfd a8c17bfd 6dbf27e8 6cc127e8 a9037e1f 885ffe09 c809fe0b 085ffe09 d53b4209 d51b4209 d53b0029 d50b7b2c d50b752c 35000009 b7f8001b 79401203 aa1103e0 2a0903e2",
            got);
    }

    [Fact]
    public void ColdPartResolvesApart()
    {
        // hot: cbnz x9, cold; b.eq cold; (back:) ret   cold: b back
        var a = new Arm64();
        int cold = a.NewLabel(), back = a.NewLabel();
        a.Cbnz(9, cold);
        a.BCond(0, cold);
        a.Bind(back);
        a.Ret();
        a.MarkCold();
        a.Bind(cold);
        a.B(back);
        Assert.True(a.Resolve());
        Assert.Equal(0xb5000069u, a.Words[0]); // cbnz x9, +3 words in one piece
        const long hot = 0x4000_0000, far = hot + 0x40000;
        Assert.True(a.Resolve(hot, far));
        static long Imm19(uint w) => (long)((int)(w << 8) >> 13);
        Assert.Equal(0x40000 / 4, Imm19(a.Words[0]));
        Assert.Equal(0x40000 / 4 - 1, Imm19(a.Words[1]));
        long b = (int)(a.Words[3] << 6) >> 6;
        Assert.Equal(-(0x40000 - 8) / 4, b);
        // A conditional branch reaches 1 MiB, no further.
        Assert.False(a.Resolve(hot, hot + (2 << 20)));
    }

    [Theory]
    [InlineData(0xc8e0fc41u, true)] // casal x0, x1, [x2]
    [InlineData(0x08e0fc41u, true)] // casalb w0, w1, [x2]
    [InlineData(0xf8e00041u, true)] // ldaddal x0, x1, [x2]
    [InlineData(0xb8e08041u, true)] // swpal w0, w1, [x2]
    [InlineData(0x78e03041u, true)] // ldsetalh w0, w1, [x2]
    [InlineData(0xc8e07c41u, false)] // casa x0, x1, [x2]
    [InlineData(0x88a0fc41u, false)] // casl w0, w1, [x2]
    [InlineData(0xc8a07c41u, false)] // cas x0, x1, [x2]
    [InlineData(0xf8a00041u, false)] // ldadda x0, x1, [x2]
    [InlineData(0xb8600041u, false)] // ldaddl w0, w1, [x2]
    [InlineData(0xf8bfc040u, false)] // ldapr x0, [x2]
    [InlineData(0x4860fc82u, false)] // caspal x0, x1, x2, x3, [x4] (kwemu's)
    public void FullyOrderedAtomics(uint w, bool full)
    {
        // Encodings from clang --target=aarch64 -march=armv8.3-a.
        Assert.Equal(full, A64.FullyOrdered(w));
    }
}
