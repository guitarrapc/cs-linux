using System.Buffers.Binary;
using CsLinux.Jit.Block;
using Xunit;

namespace CsLinux.Tests;

/// <summary>The memory of the block JIT's code (<see cref="MachineConfig.JitCodeBytes"/>), as go-linux's TestCodeMemoryBytes.</summary>
public sealed class JitCodeMemoryTests
{
    private const long MiB = 1 << 20;

    [Theory]
    [InlineData(0)]
    [InlineData(64 * MiB - 1)]
    [InlineData(1024 * MiB + 1)]
    [InlineData(-1)]
    public void SizesOutOfRangeAreRefused(long bytes) =>
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { Jit = GuestJit.BasicBlock, JitCodeBytes = bytes }));

    /// <summary>
    /// A program of more code than fits runs to its end and right, on one CPU and with the CPUs'
    /// shared memory, and the code stays within its bound.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MoreCodeThanFitsRunsRight(int cpus)
    {
        if (!NativeCode.Supported) return;
        string dir = Directory.CreateTempSubdirectory("cslinux-code-").FullName;
        try
        {
            const int Blocks = 500_000, Rounds = 12;
            var (elf, want) = LongProgram(Blocks, Rounds);
            File.WriteAllBytes(Path.Combine(dir, "long"), elf);
            var config = new MachineConfig { Cpus = cpus, Jit = GuestJit.BasicBlock, JitCodeBytes = 64 * MiB, ExecTimeout = TimeSpan.FromMinutes(3) };
            config.Mounts.Add(new Mount(dir, "/long", readOnly: true));
            using var m = new Machine(config);
            _ = m.RunAsync();
            string run = string.Join(" & ", Enumerable.Repeat("/tmp/long | od -An -tx8 -N8", cpus));
            await m.ExecAsync(new GuestCommand("sh", "-c", "cp /long/long /tmp/long; chmod +x /tmp/long"));
            // How much of it is translated by its end depends on the host: run again, the rest is.
            for (int k = 0; k < 10 && m.JitStats.Resets == 0; k++)
            {
                var r = await m.ExecAsync(new GuestCommand("sh", "-c", $"({run}; wait)"));
                Assert.Equal(string.Concat(Enumerable.Repeat($" {want:x16}\n", cpus)), r.Stdout);
                if (m.Direct != null) return; // The processor runs it.
            }
            var stats = m.JitStats;
            Assert.True(stats.Resets > 0, $"{stats}: the code fitted");
            Assert.InRange(stats.CodeBytes, 1, 64 * MiB);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>A static program of many different blocks, run in order a number of times, which writes its x0 out; and that x0.</summary>
    private static (byte[] Elf, ulong X0) LongProgram(int blocks, int rounds)
    {
        const ulong Base = 0x400000;
        var code = new List<uint>
        {
            0xd2800000, // mov x0, #0
            0xd2800001u | (uint)rounds << 5, // mov x1, #rounds
        };
        int loop = code.Count;
        for (int i = 0; i < blocks; i++)
        {
            code.Add(0x91000000u | (uint)(i & 0xfff) << 10); // add x0, x0, #i
            code.Add(0xcac01c00); // eor x0, x0, x0, ror #7
            code.Add(0xf1000000u | (uint)(i & 7) << 10 | 0x1f); // cmp x0, #(i & 7)
            code.Add(0x9a800400); // cinc x0, x0, ne (csinc x0, x0, x0, eq)
            code.Add(0x14000001); // b the next
        }
        code.Add(0xd1000421); // sub x1, x1, #1
        // The way back is too far for a cbnz.
        code.Add(0xb4000041); // cbz x1, over the next
        code.Add(0x14000000 | (uint)(loop - code.Count) & 0x3ffffff);
        code.AddRange([
            0xd10043ff, // sub sp, sp, #16
            0xf90003e0, // str x0, [sp]
            0xd2800020, // mov x0, #1
            0x910003e1, // mov x1, sp
            0xd2800102, // mov x2, #8
            0xd2800808, // mov x8, #64 (write)
            0xd4000001, // svc #0
            0xd2800000, // mov x0, #0
            0xd2800ba8, // mov x8, #93 (exit)
            0xd4000001,
        ]);
        ulong x = 0;
        for (int r = 0; r < rounds; r++)
            for (int i = 0; i < blocks; i++)
            {
                x += (ulong)(i & 0xfff);
                x ^= ulong.RotateRight(x, 7);
                if (x != (ulong)(i & 7)) x++;
            }
        var elf = new byte[120 + 4 * code.Count];
        ReadOnlySpan<byte> ident = [0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1];
        ident.CopyTo(elf);
        void U16(int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(at), (ushort)v);
        void U32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(at), v);
        void U64(int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(at), v);
        U16(16, 2); U16(18, 183); U32(20, 1); U64(24, Base + 120); U64(32, 64); U16(52, 64); U16(54, 56); U16(56, 1);
        U32(64, 1); U32(68, 5); U64(72, 0); U64(80, Base); U64(88, Base); U64(96, (ulong)elf.Length); U64(104, (ulong)elf.Length); U64(112, 4096);
        for (int i = 0; i < code.Count; i++) U32(120 + 4 * i, code[i]);
        return (elf, x);
    }
}
