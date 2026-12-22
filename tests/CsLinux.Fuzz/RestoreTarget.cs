using System.Buffers.Binary;
using System.Text;

namespace CsLinux.Fuzz;

/// <summary>
/// A snapshot file that passes its checks, restored and run (cslinux --restore FILE): its header
/// (the vsock, balloon and clock state the host takes from it) and its memory may hold anything.
/// The input is the header's JSON and patches of the memory (u32 offset into the runs, u16 length,
/// the bytes), over a snapshot of a booted machine; the restored machine runs `true`. The guest
/// may fail in any way; the host must end it with an error, in time.
/// </summary>
internal sealed class RestoreTarget : ITarget
{
    public string Name => "restore";
    public string Description => "a snapshot file with any header and memory, restored and run (--restore)";
    public bool Slow => true;
    public TimeSpan Timeout => TimeSpan.FromSeconds(90);
    public long MaxAllocated(byte[] input) => 1L << 30;

    private const string Magic = "cs-linux snapshot\n";
    private static byte[]? s_memory;
    private static byte[]? s_header;

    /// <summary>
    /// The snapshot the inputs patch: kept in a file (CSLINUX_FUZZ_BASE, else one per kernel build
    /// in the temp directory), so that an input replays over the same memory in another process.
    /// </summary>
    private static void Base()
    {
        if (s_memory is not null) return;
        string path = Environment.GetEnvironmentVariable("CSLINUX_FUZZ_BASE") is { Length: > 0 } given ? given
            : Path.Combine(Path.GetTempPath(), "cslinux-fuzz", $"restore-base-{MachineSnapshot.KernelDigestFor(1)[..16]}.snap");
        if (!File.Exists(path))
        {
            using var m = new Machine(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(60) });
            _ = m.RunAsync();
            var r = m.ExecAsync(new GuestCommand("true")).GetAwaiter().GetResult();
            if (r.ExitCode != 0) throw new InvalidOperationException("the base machine did not run true");
            var file = new MemoryStream();
            m.SnapshotAsync().GetAwaiter().GetResult().WriteTo(file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path + ".tmp", file.ToArray());
            File.Move(path + ".tmp", path, overwrite: true);
        }
        Console.WriteLine($"restore: the base snapshot is {path} (CSLINUX_FUZZ_BASE)");
        var all = File.ReadAllBytes(path);
        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(all.AsSpan(Magic.Length));
        s_header = all.AsSpan(Magic.Length + 4, length).ToArray();
        s_memory = all[(Magic.Length + 4 + length)..];
    }

    public IEnumerable<byte[]> Seeds()
    {
        Base();
        var h = s_header!;
        byte[] Input(byte[] header, params (uint At, byte[] Bytes)[] patches)
        {
            var ms = new MemoryStream();
            var u = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(u, (uint)header.Length);
            ms.Write(u);
            ms.Write(header);
            foreach (var (at, bytes) in patches)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(u, at);
                ms.Write(u);
                ms.Write([(byte)bytes.Length, (byte)(bytes.Length >> 8)]);
                ms.Write(bytes);
            }
            return ms.ToArray();
        }
        yield return Input(h);
        yield return Input(h, (100000, new byte[64]), (2000000, Enumerable.Repeat((byte)0xff, 300).ToArray()));
        // A balloon the snapshot says the machine had.
        var text = Encoding.UTF8.GetString(h);
        if (!text.Contains("\"balloon\""))
            yield return Input(Encoding.UTF8.GetBytes(text.TrimEnd('}') + ",\"balloon\":{\"device\":1,\"status\":15,\"features\":4294967328,\"actual\":3,\"queues\":[{\"index\":2,\"num\":128,\"desc\":65536,\"avail\":69632,\"used\":73728,\"lastAvail\":5}]}}"));
    }

    /// <summary>
    /// An integer division by zero (or of the least value by -1) in the translated kernel: the
    /// wasm trap of i32/i64.div and rem, which the converted code leaves to .NET's own exceptions.
    /// </summary>
    private static bool KernelTrap(Exception? e) =>
        e is DivideByZeroException or OverflowException
        && e.TargetSite?.DeclaringType?.Namespace?.StartsWith("LinuxWasm2Cs", StringComparison.Ordinal) == true;

    public void Run(byte[] input)
    {
        Base();
        if (input.Length < 4) return;
        int hl = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(input), (uint)(input.Length - 4));
        var memory = (byte[])s_memory!.Clone();
        for (int at = 4 + hl; at + 6 <= input.Length;)
        {
            uint off = BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(at));
            int n = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(input.AsSpan(at + 4)), input.Length - at - 6);
            // Past the runs' headers: patches go into pages, mostly.
            int to = (int)(off % (uint)memory.Length);
            input.AsSpan(at + 6, Math.Min(n, memory.Length - to)).CopyTo(memory.AsSpan(to));
            at += 6 + n;
        }
        var file = new MemoryStream();
        file.Write(Encoding.ASCII.GetBytes(Magic));
        var u = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u, (uint)hl);
        file.Write(u);
        file.Write(input, 4, hl);
        file.Write(memory);
        file.Position = 0;
        // The snapshot file itself, to try with cslinux --restore.
        if (Environment.GetEnvironmentVariable("CSLINUX_FUZZ_SNAPSHOT") is { Length: > 0 } dump) File.WriteAllBytes(dump, file.ToArray());
        var snapshot = MachineSnapshot.Read(file);
        Machine m;
        try
        {
            m = Machine.Restore(snapshot, new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(20) });
        }
        catch (ArgumentException e) when (e.GetType() == typeof(ArgumentException))
        {
            // The config does not fit the snapshot (a network, an image): the CLI's message.
            throw new InvalidDataException(e.Message);
        }
        using (m)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var run = m.RunAsync(cts.Token);
            try
            {
                m.ExecAsync(new GuestCommand("true"), cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
            }
            catch (InvalidOperationException) when (Ended(run))
            {
                // The machine stopped (the guest's kernel ended): ExecAsync says so, and the
                // machine's end says why (the CLI shows a kernel panic).
                if (Environment.GetEnvironmentVariable("CSLINUX_FUZZ_VERBOSE") is { Length: > 0 })
                    Console.WriteLine($"restore: the machine ended: {(run.IsCompletedSuccessfully ? $"{run.Result.Kind} {run.Result.Message}" : run.Exception?.ToString())}");
            }
            cts.Cancel();
            try
            {
                if (!run.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("the machine did not stop within 20s of its cancel");
            }
            catch (AggregateException e) when (e.InnerException is OperationCanceledException)
            {
            }
            catch (AggregateException e) when (e.InnerException is { } inner && (!Targets.IsBug(inner) || inner.InnerException is Wasm2Cs.Runtime.WasmTrap || KernelTrap(inner.InnerException)))
            {
                // The guest's end, reported as the machine's: a kernel that trapped on memory
                // that is no kernel's is the sandbox holding.
            }
        }
    }

    private static bool Ended(Task t)
    {
        try
        {
            t.Wait(TimeSpan.FromSeconds(20));
        }
        catch (AggregateException)
        {
        }
        return t.IsCompleted;
    }

    public bool Clean(Exception e) => Targets.CleanByDefault(e) || e is GuestCommandException or ExecOutputLimitException;
}
