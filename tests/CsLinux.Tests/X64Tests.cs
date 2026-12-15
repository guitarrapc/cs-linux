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
        Assert.Equal("4d8ba7f8000000", Bytes(a => a.Load(R.R12, new Mem(R.R15, 0xf8))));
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
        Assert.Equal("4983871001000001", Bytes(a => a.AluImm(X64.Add, new Mem(R.R15, 0x110), 1)));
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
}
