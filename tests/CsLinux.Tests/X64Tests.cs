using CsLinux.Jit.Block;
using Xunit;

namespace CsLinux.Tests;

/// <summary>The native backend's assembler against encodings checked with objdump.</summary>
public sealed class X64Tests
{
    private static unsafe string Bytes(Action<X64> emit)
    {
        var a = new X64();
        emit(a);
        a.Resolve();
        var buf = new byte[a.Length];
        fixed (byte* p = buf) a.CopyTo(p, p);
        return Convert.ToHexString(buf).ToLowerInvariant();
    }

    [Fact]
    public void Moves()
    {
        Assert.Equal("4889d8", Bytes(a => a.Mov(R.Rax, R.Rbx)));
        Assert.Equal("4489c0", Bytes(a => a.Mov(R.Rax, R.R8, false)));
        // r15 points StateLayout.Bias (128) bytes into the state: offset 0xf8 is disp8 0x78.
        Assert.Equal("4d8b6778", Bytes(a => a.Load(R.R12, new Mem(R.R15, 0xf8))));
        Assert.Equal("0fb63402", Bytes(a => a.Load(R.Rsi, new Mem(R.Rdx, 0, R.Rax, 1), 1)));
        Assert.Equal("498d442d00", Bytes(a => a.Lea(R.Rax, new Mem(R.R13, 0, R.Rbp, 1))));
    }

    [Fact]
    public void LeaOfTheCodesStart()
    {
        // lea r11, [rip-9] after two nops: the code's first byte.
        Assert.Equal("90904c8d1df7ffffff", Bytes(a => { a.Byte(0x90); a.Byte(0x90); a.LeaStart(R.R11); }));
        Assert.Equal("488d05f9ffffff", Bytes(a => a.LeaStart(R.Rax)));
    }

    [Fact]
    public void Arithmetic()
    {
        Assert.Equal("4983879000000001", Bytes(a => a.AluImm(X64.Add, new Mem(R.R15, 0x110), 1)));
        Assert.Equal("4983ee03", Bytes(a => a.AluImm(X64.Sub, R.R14, 3)));
        Assert.Equal("c1c906", Bytes(a => a.Shift(X64.Ror, R.Rcx, 6, false)));
        Assert.Equal("480fafca", Bytes(a => a.Imul(R.Rcx, R.Rdx)));
    }

    [Fact]
    public void Sse()
    {
        Assert.Equal("660f74c1", Bytes(a => a.Sse(0x66, 0, 1, 0x74)));
        Assert.Equal("f30f6f4120", Bytes(a => a.Sse(0xf3, 0, new Mem(R.Rcx, 0x20), 0x6f)));
        Assert.Equal("660f3829c1", Bytes(a => a.Sse(0x66, 0, 1, 0x38, 0x29)));
    }

    [Fact]
    public unsafe void ColdPartGoesApart()
    {
        // hot: lea r11, start; jne cold; jmp abs   cold: jmp hot (back to the jne's end)
        var a = new X64();
        int cold = a.NewLabel(), back = a.NewLabel();
        a.LeaStart(R.R11);
        a.J(CC.NE, cold);
        a.Bind(back);
        a.JmpTo(0x5000_0000);
        a.MarkCold();
        a.Bind(cold);
        a.Jmp(back);
        int split = a.Split;
        var hot = new byte[split];
        var rest = new byte[a.Length - split];
        const long hotRun = 0x4000_0000, coldRun = 0x4800_0000;
        fixed (byte* h = hot)
        fixed (byte* c = rest)
            a.CopyTo(h, (byte*)hotRun, c, (byte*)coldRun);
        int Rel(byte[] b, int at) => BitConverter.ToInt32(b, at);
        // lea r11, [rip + rel]: rip is hotRun + 7.
        Assert.Equal(hotRun, hotRun + 7 + Rel(hot, 3));
        // jne cold (0f 85 rel32 at 9): to coldRun.
        Assert.Equal(coldRun, hotRun + 13 + Rel(hot, 9));
        // jmp abs (e9 rel32 at 14).
        Assert.Equal(0x5000_0000, hotRun + 18 + Rel(hot, 14));
        // cold: jmp back (e9 rel32 at 1): to hotRun + 13.
        Assert.Equal(hotRun + 13, coldRun + 5 + Rel(rest, 1));
        Assert.Equal(coldRun + 1, a.RunAt(split + 1, hotRun, coldRun));
    }
}
