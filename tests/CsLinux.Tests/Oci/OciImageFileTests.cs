using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CsLinux.Oci;
using Xunit;
using static CsLinux.Tests.Oci.OciKit;

namespace CsLinux.Tests.Oci;

/// <summary>
/// A port of go-linux's oci/embed_test.go, image_file_errors_test.go, apply_internal_test.go and
/// open_internal_test.go: the converted image's file, written out and read back.
/// </summary>
public sealed class OciImageFileTests : OciTestBase
{
    private static byte[] Written(OciImage image)
    {
        var file = new MemoryStream();
        image.WriteTo(file);
        return file.ToArray();
    }

    // An image WriteTo writes to one file is the same image again through Read, from bytes in
    // memory as a program embeds them: its files and its configuration, with nothing converted and
    // no cache.
    [Fact]
    public async Task ImageWrittenOutIsReadFromMemory()
    {
        var opts = NewOptions();
        var image = Load(Archived(Dir, LayoutOf(Dir, TestImage())), opts);
        var data = Written(image);
        // The file is the cache's file of the image.
        var cached = OciImage.List(opts);
        Assert.Single(cached);
        var matches = Directory.GetFiles(opts.CacheDirectory!, cached[0].Id + ".*");
        Assert.Single(matches);
        Assert.Equal(System.IO.File.ReadAllBytes(matches[0]), data);

        var read = Keep(OciImage.Read(new MemoryStream(data, writable: false)));
        Assert.Equal(image.Size, read.Size);
        Assert.Equal(JsonSerializer.Serialize(image.Config), JsonSerializer.Serialize(read.Config));
        var vm = Boot(read);
        Assert.Equal("1000 hello /work/made\nfrom the first layer\n", await Sh(vm, "echo \"$(id -u) $GREETING $(pwd)\"; cat /data/keep"));
    }

    // Read refuses what is no converted image, and the file of an image another version converted
    // another way.
    [Fact]
    public void ReadRefusesWhatIsNoConvertedImage()
    {
        var image = Load(Archived(Dir, LayoutOf(Dir, TestImage())), NewOptions());
        var file = Written(image);
        // The conversion is the u64 after the line of 15 bytes that follows the file system.
        var other = file.ToArray();
        int at = (int)image.Size + "go-linux image\n".Length;
        BinaryPrimitives.WriteUInt64LittleEndian(other.AsSpan(at), BinaryPrimitives.ReadUInt64LittleEndian(other.AsSpan(at)) + 1);
        foreach (var (name, data) in new[] { ("empty", Array.Empty<byte>()), ("no image", Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("not an image ", 100)))), ("file system only", file[..(int)image.Size]) })
            Assert.True(Record.Exception(() => OciImage.Read(new MemoryStream(data))) is not null, $"{name}: Read succeeded");
        Assert.Throws<ImageConversionException>(() => OciImage.Read(new MemoryStream(other)));
        // A configuration that is no JSON, or of another shape: an InvalidDataException, not a
        // JsonException (found by tests/CsLinux.Fuzz).
        foreach (var config in new[] { "{\"Cmd\":"u8.ToArray(), "{\"Cmd\":7}"u8.ToArray() })
        {
            var broken = file[..(at + 8)].Concat(BitConverter.GetBytes((ulong)config.Length)).Concat(config).ToArray();
            Assert.Throws<InvalidDataException>(() => OciImage.Read(new MemoryStream(broken)));
        }
    }

    // An extended header that says it is larger than .NET's reader takes, in a layer and in an image's
    // archive: an InvalidDataException too, not the reader's InvalidOperationException (found by tests/CsLinux.Fuzz).
    [Theory]
    [InlineData('x')]
    [InlineData('g')]
    [InlineData('L')]
    public void ATarHeaderOfAnImpossibleSizeIsADamagedImage(char type)
    {
        var header = new byte[1024];
        Encoding.ASCII.GetBytes("header").CopyTo(header, 0);
        Encoding.ASCII.GetBytes("0000644\00000000\00000000\077777777777\000000000000\0").CopyTo(header, 100);
        header[156] = (byte)type;
        Encoding.ASCII.GetBytes(type == 'L' ? "ustar  \0" : "ustar\000").CopyTo(header, 257);
        header.AsSpan(148, 8).Fill((byte)' ');
        int sum = 0;
        foreach (byte b in header.AsSpan(0, 512)) sum += b;
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);

        using var output = new FileStream(Path.Combine(Dir, "tree"), FileMode.Create, FileAccess.ReadWrite);
        using var tree = new RootFsTree(output.SafeFileHandle);
        Assert.Throws<InvalidDataException>(() => OciImage.ApplyLayer(tree, new MemoryStream(header)));
        string archive = Path.Combine(Dir, "image.tar");
        System.IO.File.WriteAllBytes(archive, header);
        Assert.Throws<InvalidDataException>(() => Load(archive, NewOptions()));
    }

    /// <summary>A stream with room for so many bytes, which fails once they are taken.</summary>
    private sealed class RoomFor(int room) : Stream
    {
        public readonly MemoryStream Written = new();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            int n = Math.Min(buffer.Length, room);
            room -= n;
            Written.Write(buffer[..n]);
            if (n < buffer.Length) throw new IOException("no room left");
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // WriteTo passes on the error of a writer that fails, in the file system or in what follows it,
    // having written what the writer took.
    [Fact]
    public void ImageWriteToReportsAWriterThatFails()
    {
        var image = Load(LayoutOf(Dir, Plain("written out")), NewOptions());
        foreach (int room in new[] { 0, (int)image.Size, (int)image.Size + 3 })
        {
            var w = new RoomFor(room);
            var e = Assert.Throws<IOException>(() => image.WriteTo(w));
            Assert.Equal("no room left", e.Message);
            Assert.Equal(room, w.Written.Length);
        }
    }

    // Read refuses a converted image's file whose rest is not what WriteTo writes after the file
    // system: a configuration longer than the file or than any, one that is not JSON, and a file
    // cut short. It takes a file with more after it, which is no part of it, and a file of the host.
    [Fact]
    public void ReadRefusesABrokenTrailer()
    {
        var image = Load(LayoutOf(Dir, Plain("read back")), NewOptions());
        var file = Written(image);
        // The file system is followed by a line of 15 bytes, the conversion (u64), the
        // configuration's length (u64) and the configuration.
        int lengthAt = (int)image.Size + 15 + 8, start = lengthAt + 8;
        Assert.Equal(file.Length, start + (int)BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(lengthAt)));
        Assert.Equal((byte)'{', file[start]);
        var longer = file.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(longer.AsSpan(lengthAt), (ulong)longer.Length);
        var largest = file.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(largest.AsSpan(lengthAt), 1UL << 40);
        var notJson = file.ToArray();
        notJson[start] = (byte)'[';
        foreach (var (name, data) in new[]
        {
            ("a configuration longer than the file", longer), ("a configuration larger than any", largest), ("a configuration that is not JSON", notJson),
            ("the file cut within its configuration", file[..^1]), ("the file cut before its configuration", file[..(start - 1)]),
        })
            Assert.True(Record.Exception(() => OciImage.Read(new MemoryStream(data))) is not null, $"{name}: Read made an image");
        // The file as it was written is an image, with more after it too.
        Assert.Equal(image.Size, OciImage.Read(new MemoryStream(file)).Size);
        Assert.Equal(image.Size, OciImage.Read(new MemoryStream([.. file, .. "more"u8])).Size);
        // A file of the host, as it is.
        string path = Path.Combine(Dir, "image");
        System.IO.File.WriteAllBytes(path, file);
        using var read = OciImage.Read(path);
        Assert.Equal(JsonSerializer.Serialize(image.Config), JsonSerializer.Serialize(read.Config));
    }

    // Read names the file of an earlier go-linux (the configuration before its length, the
    // conversion and the line that ended the file) by its conversion; and it refuses a file system
    // of no blocks, and names a file system cut short.
    [Fact]
    public void ReadTellsWhatItReads()
    {
        var image = Load(LayoutOf(Dir, Plain("told")), NewOptions());
        var file = Written(image);
        var raw = JsonSerializer.SerializeToUtf8Bytes(image.Config);
        var earlier = new MemoryStream();
        earlier.Write(file.AsSpan(0, (int)image.Size));
        earlier.Write(raw);
        Span<byte> u64 = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(u64, (ulong)raw.Length);
        earlier.Write(u64);
        BinaryPrimitives.WriteUInt64LittleEndian(u64, 5);
        earlier.Write(u64);
        earlier.Write("go-linux image\n"u8);
        earlier.Position = 0;
        Assert.Throws<ImageConversionException>(() => OciImage.Read(earlier));

        // A superblock of no blocks would have what follows it read from the file's start.
        var noBlocks = file.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(noBlocks.AsSpan(1024 + 36), 0);
        Assert.ThrowsAny<Exception>(() => OciImage.Read(new MemoryStream(noBlocks)));
        // The message is the subject here: it names the file system, not what follows it.
        var e = Assert.ThrowsAny<Exception>(() => OciImage.Read(new MemoryStream(file[..((int)image.Size - 1)])));
        Assert.Contains("file system is cut short", e.Message);
    }

    // A gzip layer is read to its end, after the archive in it: its checksum is held against what
    // it gave, so a layer whose archive reads well and whose checksum is wrong is refused.
    [Fact]
    public void ApplyReadsAGzipLayerToItsEnd()
    {
        var layer = Gzipped(Layer(File("a", "hello\n")));
        // The trailer of gzip is the CRC-32 of the content and its size.
        var wrong = layer.ToArray();
        wrong[^8] ^= 0xFF;
        Load(LayoutOf(Dir, Build(Config(), Layer(File("a", "hello\n")))), NewOptions());
        var image = Build(Config());
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(image.Blobs[image.Manifest])!.AsObject();
        image.Blobs.Remove(image.Manifest);
        image.Blobs[DigestOf(wrong)] = wrong;
        manifest["layers"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["mediaType"] = "application/vnd.oci.image.layer.v1.tar+gzip", ["digest"] = DigestOf(wrong), ["size"] = wrong.Length });
        var raw = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        image.Manifest = DigestOf(raw);
        image.Blobs[image.Manifest] = raw;
        var e = Assert.ThrowsAny<Exception>(() => Load(LayoutOf(Dir, image), NewOptions()));
        Assert.Contains("layer 1 of 1", e.Message);
    }

    // An image of the cache stays usable when its file is converted again or removed while it is
    // open: a machine started on it afterwards reads it as it was.
    [Fact]
    public async Task OpenFileIsReplacedAndRemoved()
    {
        var opts = NewOptions();
        var image = Load(LayoutOf(Dir, Small("kept\n")), opts);
        foreach (var f in Converted(opts)) System.IO.File.Delete(f);
        Assert.Empty(Converted(opts));
        var vm = Boot(image);
        Assert.Equal("kept\n", await Sh(vm, "cat /content"));
    }
}
