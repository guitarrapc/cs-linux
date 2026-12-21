using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace CsLinux.Tests;

/// <summary>go-linux's snapshot_file_test.go: the file a snapshot is written to and read from.</summary>
public sealed class SnapshotFileTests : IDisposable
{
    private const string Magic = "cs-linux snapshot\n";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly string _temp = Directory.CreateTempSubdirectory("cslinux-snapfile-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;

    private static async Task<string> ShAsync(Machine m, string script, string? user = null)
    {
        var r = await m.ExecAsync(new GuestCommand("sh", "-c", script) { User = user }, Deadline());
        Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    private static async Task<byte[]> SnapshotFileAsync(MachineConfig? config = null)
    {
        using var m = new Machine(config ?? new MachineConfig { ExecTimeout = Timeout });
        _ = m.RunAsync();
        await ShAsync(m, "true");
        var file = new MemoryStream();
        (await m.SnapshotAsync(Deadline())).WriteTo(file);
        return file.ToArray();
    }

    /// <summary>The header of a snapshot file and the memory after it.</summary>
    private static (JsonObject Header, byte[] Memory) HeaderOf(byte[] file)
    {
        Assert.Equal(Magic, Encoding.ASCII.GetString(file, 0, Magic.Length));
        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(Magic.Length));
        int start = Magic.Length + 4;
        return (JsonNode.Parse(file.AsSpan(start, length))!.AsObject(), file[(start + length)..]);
    }

    private static byte[] WithHeader(byte[] header, byte[] memory)
    {
        var file = new MemoryStream();
        file.Write(Encoding.ASCII.GetBytes(Magic));
        var u = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u, (uint)header.Length);
        file.Write(u);
        file.Write(header);
        file.Write(memory);
        return file.ToArray();
    }

    /// <summary>A stream of room bytes, which fails once they are taken.</summary>
    private sealed class RoomFor(int room) : Stream
    {
        public int Taken { get; private set; }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            int n = Math.Min(buffer.Length, room - Taken);
            Taken += n;
            if (n < buffer.Length) throw new IOException("full");
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Taken;
        public override long Position { get => Taken; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>WriteTo passes on the error of a stream that fails, in the header or in the memory, and writes no more after it.</summary>
    [Fact]
    public async Task WriteToReportsAStreamThatFails()
    {
        byte[] file = await SnapshotFileAsync();
        var snapshot = MachineSnapshot.Read(new MemoryStream(file));
        int header = Magic.Length + 4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(Magic.Length));
        foreach (var (what, room) in new[] { ("no room", 0), ("room for the header", header), ("room for the header and a run's start", header + 16), ("room for all but a byte", file.Length - 1) })
        {
            var w = new RoomFor(room);
            Assert.True(Record.Exception(() => snapshot.WriteTo(w)) is IOException { Message: "full" }, what);
            Assert.Equal(room, w.Taken);
        }
        var whole = new MemoryStream();
        snapshot.WriteTo(whole);
        Assert.Equal(file, whole.ToArray());
    }

    /// <summary>
    /// Read refuses a file whose header is not one WriteTo writes. A file that ends early is an
    /// EndOfStreamException, and the others an InvalidDataException (also for JSON that is broken:
    /// the CLI shows that as a message, not a stack trace).
    /// </summary>
    [Fact]
    public async Task ReadRefusesABrokenHeader()
    {
        byte[] good = await SnapshotFileAsync();
        var (header, memory) = HeaderOf(good);
        byte[] Changed(string key, JsonNode? value)
        {
            var h = header.DeepClone().AsObject();
            h[key] = value;
            return WithHeader(JsonSerializer.SerializeToUtf8Bytes(h), memory);
        }
        int runs = header["runs"]!.GetValue<int>();
        foreach (var (what, file, kind) in new (string, byte[], Type)[]
        {
            ("another magic", [.. "not a snapshot at all, no"u8], typeof(InvalidDataException)),
            ("a header larger than a megabyte", Changed("padding", new string('a', 2 << 20)), typeof(InvalidDataException)),
            ("a header longer than the file", WithHeader("{\"version\":1}"u8.ToArray(), [])[..(Magic.Length + 10)], typeof(EndOfStreamException)),
            ("a header that is not JSON", WithHeader("{\"version\":"u8.ToArray(), memory), typeof(InvalidDataException)),
            ("a header of another shape", WithHeader("{\"version\":null}"u8.ToArray(), memory), typeof(InvalidDataException)),
            ("another version", Changed("version", 99), typeof(InvalidDataException)),
            ("a negative number of runs", Changed("runs", -1), typeof(InvalidDataException)),
            ("more runs than the file has", Changed("runs", runs + 1), typeof(EndOfStreamException)),
            ("another kernel", Changed("kernel", "0000"), typeof(InvalidDataException)),
            ("a mount path that is not absolute", Changed("mounts", new JsonArray("mnt")), typeof(InvalidDataException)),
            ("a program path that is the root", Changed("programs", new JsonArray("/")), typeof(InvalidDataException)),
        })
        {
            var e = Record.Exception(() => MachineSnapshot.Read(new MemoryStream(file)));
            Assert.True(e is not null && kind.IsInstanceOfType(e), $"{what}: {e?.GetType().Name}: {e?.Message}, want {kind.Name}");
        }
        Assert.NotNull(MachineSnapshot.Read(new MemoryStream(Changed("version", header["version"]!.GetValue<int>()))));
    }

    /// <summary>
    /// A run's size comes from the file: one that claims more than the file holds is refused
    /// before its memory is allocated, so that a small file cannot make Read take gigabytes
    /// (found by tests/CsLinux.Fuzz). A file read from a stream that cannot seek allocates as the
    /// data arrives.
    /// </summary>
    [Fact]
    public async Task ReadAllocatesNoMoreThanTheFileHolds()
    {
        byte[] good = await SnapshotFileAsync();
        var (header, _) = HeaderOf(good);
        var h = header.DeepClone().AsObject();
        h["runs"] = 1;
        var run = new byte[16 + 4096];
        BinaryPrimitives.WriteUInt64LittleEndian(run, 0);
        // All of the machine's memory in one run, of which the file holds a page.
        BinaryPrimitives.WriteUInt64LittleEndian(run.AsSpan(8), Math.Min(header["memoryBytes"]!.GetValue<ulong>(), int.MaxValue / 4096 * 4096UL));
        var file = WithHeader(JsonSerializer.SerializeToUtf8Bytes(h), run);
        foreach (var (what, stream) in new (string, Func<Stream>)[] { ("seekable", () => new MemoryStream(file)), ("not seekable", () => new BufferedStream(new NoSeek(file))) })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.ThrowsAny<EndOfStreamException>(() => MachineSnapshot.Read(stream()));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 64 << 20, $"{what}: Read allocated {allocated >> 20} MiB for a file of {file.Length} bytes");
        }
    }

    private sealed class NoSeek(byte[] data) : Stream
    {
        private readonly MemoryStream _in = new(data);
        public override int Read(byte[] buffer, int offset, int count) => _in.Read(buffer, offset, count);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A snapshot file keeps the paths of the machine's mounts and programs: a machine restored
    /// from it without them has the mounts detached and the programs' files removed, also a
    /// mount the guest had unmounted itself.
    /// </summary>
    [Fact]
    public async Task SnapshotFileKeepsTheMachinesMountsAndPrograms()
    {
        string files = Directory.CreateDirectory(Path.Combine(_temp, "files")).FullName;
        File.WriteAllText(Path.Combine(files, "note"), "from the host\n");
        var config = new MachineConfig { ExecTimeout = Timeout };
        config.Mounts.Add(new Mount(files, "/mnt/kept"));
        config.Mounts.Add(new Mount(files, "/mnt/unmounted"));
        config.Programs.Add(new HostProgram("/usr/bin/hosted", (_, _) => Task.FromResult(0)));
        byte[] file;
        using (var vm = new Machine(config))
        {
            _ = vm.RunAsync();
            Assert.Equal("from the host\nran\n", await ShAsync(vm, "umount /mnt/unmounted && cat /mnt/kept/note && hosted && echo ran", "root"));
            var saved = new MemoryStream();
            (await vm.SnapshotAsync(Deadline())).WriteTo(saved);
            file = saved.ToArray();
        }
        using var restored = Machine.Restore(MachineSnapshot.Read(new MemoryStream(file)), new MachineConfig { ExecTimeout = Timeout });
        _ = restored.RunAsync();
        Assert.Equal("kept detached\nunmounted detached\nno program\n", await ShAsync(restored,
            "cat /mnt/kept/note 2>/dev/null; mountpoint -q /mnt/kept || echo kept detached; mountpoint -q /mnt/unmounted || echo unmounted detached; ls /usr/bin/hosted 2>/dev/null || echo no program"));
    }
}
