using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using CsLinux.Bundles;
using CsLinux.Cli;
using CsLinux.Oci;
using CsLinux.Tests.Cli;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// cslinux bundle: the file, and the program it is. The tests run under the .NET runtime, whose
/// executable cannot be a bundle, so theirs are made of a stand-in and run through
/// CSLINUX_TEST_BUNDLE; scripts/smoke-test.sh makes and runs real ones on each system.
/// </summary>
public sealed class BundleTests : IDisposable
{
    private readonly CliRun _cli = new();
    private string Dir => _cli.Home;

    public void Dispose() => _cli.Dispose();

    // --- executables ---

    private static byte[] Elf(int length = 1000)
    {
        var b = new byte[length];
        "\x7f"u8.CopyTo(b);
        "ELF"u8.CopyTo(b.AsSpan(1));
        BundleFile.Magic.CopyTo(b.AsSpan(500));
        return b;
    }

    private const int PeCertificateEntry = 64 + 24 + 112 + 32;

    private static byte[] Pe(byte[]? certificate = null)
    {
        var b = new byte[1024];
        "MZ"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x3c), 64);
        "PE\0\0"u8.CopyTo(b.AsSpan(64));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(88), 0x20b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(88 + 108), 16);
        BundleFile.Magic.CopyTo(b.AsSpan(500));
        return certificate is null ? b : SignPe(b, certificate);
    }

    /// <summary>What signtool does to a file's layout: the table at its end, and its place in the header.</summary>
    private static byte[] SignPe(byte[] file, byte[] certificate)
    {
        byte[] signed = [.. file, .. certificate];
        BinaryPrimitives.WriteUInt32LittleEndian(signed.AsSpan(PeCertificateEntry), (uint)file.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(signed.AsSpan(PeCertificateEntry + 4), (uint)certificate.Length);
        return signed;
    }

    private static readonly byte[] s_entitlements = [0xfa, 0xde, 0x71, 0x71, 0, 0, 0, 12, 1, 2, 3, 4];

    /// <summary>A Mach-O executable of a __TEXT and a __LINKEDIT segment, with or without a signature.</summary>
    private static byte[] Mach(bool signed)
    {
        const int LinkEdit = 0x4000, Strings = LinkEdit + 0x100, End = LinkEdit + 0x200;
        byte[] signature = [];
        if (signed)
        {
            // A code directory with 5 special slots (as an executable with entitlements has) and its page hashes left empty.
            var id = "cslinux\0"u8.ToArray();
            int slots = (End + 4095) / 4096, length = 88 + id.Length + (5 + slots) * 32;
            var d = new byte[length];
            void D(int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(at), v);
            D(0, 0xfade0c02);
            D(4, (uint)length);
            D(8, 0x20400);
            D(12, 0x20002);
            D(16, (uint)(88 + id.Length + 5 * 32));
            D(20, 88);
            D(24, 5);
            D(28, (uint)slots);
            D(32, End);
            d[36] = 32;
            d[37] = 2;
            d[39] = 12;
            BinaryPrimitives.WriteUInt64BigEndian(d.AsSpan(72), LinkEdit);
            BinaryPrimitives.WriteUInt64BigEndian(d.AsSpan(80), 1);
            id.CopyTo(d, 88);
            SHA256.HashData(s_entitlements).CopyTo(d, 88 + id.Length);
            var s = new byte[(12 + 16 + length + s_entitlements.Length + 15) / 16 * 16];
            void S(int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(s.AsSpan(at), v);
            S(0, 0xfade0cc0);
            S(4, (uint)(28 + length + s_entitlements.Length));
            S(8, 2);
            S(16, 28);
            S(20, 5);
            S(24, (uint)(28 + length));
            d.CopyTo(s, 28);
            s_entitlements.CopyTo(s, 28 + length);
            signature = s;
        }
        var b = new byte[End + signature.Length];
        void U32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
        MachO.Magic64.CopyTo(b);
        U32(16, signed ? 4u : 3u);
        U32(20, signed ? 184u : 168u);
        U32(32, 0x19);
        U32(36, 72);
        "__TEXT"u8.CopyTo(b.AsSpan(40));
        U32(32 + 48, LinkEdit);
        U32(104, 0x19);
        U32(108, 72);
        "__LINKEDIT"u8.CopyTo(b.AsSpan(112));
        U32(104 + 24, LinkEdit);
        U32(104 + 40, LinkEdit);
        U32(104 + 48, (uint)(b.Length - LinkEdit));
        U32(176, 2);
        U32(180, 24);
        U32(176 + 16, Strings);
        U32(176 + 20, End - Strings);
        if (signed)
        {
            U32(200, 0x1d);
            U32(204, 16);
            U32(208, End);
            U32(212, (uint)signature.Length);
        }
        BundleFile.Magic.CopyTo(b.AsSpan(1000));
        signature.CopyTo(b, End);
        return b;
    }

    private string Write(string name, byte[] data)
    {
        string path = Path.Combine(Dir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private OciImage Image() => OciImage.Load(_cli.TestImage(), new OciOptions { CacheDirectory = Path.Combine(Dir, "images") });

    private string Make(byte[] stub, string name = "made", MachineConfig? template = null, params string[] options)
    {
        string output = Path.Combine(Dir, name);
        using var image = Image();
        if (template is not null) template.Image = image;
        BundleWriter.Write(output, Write(name + ".stub", stub), image, new BundleManifest { Name = "made", Image = "img", Options = [.. options] }, template);
        return output;
    }

    private static void CheckContents(string file, byte[] stub)
    {
        using var bundle = BundleFile.Open(file);
        Assert.NotNull(bundle);
        Assert.Equal(stub.Length, bundle.StubLength);
        Assert.Equal("made", bundle.Manifest.Name);
        Assert.Equal(0, bundle.Manifest.ImageFile.Offset % 65536);
        Assert.Empty(bundle.Verify());
        using var image = bundle.OpenImage();
        Assert.Equal(["/bin/sh", "-c"], image.Config.Entrypoint);
    }

    // --- the file ---

    [Fact]
    public void AnElfBundleIsTheStubThenThePayload()
    {
        var stub = Elf();
        string file = Make(stub);
        CheckContents(file, stub);
        Assert.Equal(stub, File.ReadAllBytes(file)[..stub.Length]);
        if (!OperatingSystem.IsWindows()) Assert.True(File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserExecute));
        // Nothing half-made stays behind.
        Assert.Empty(Directory.GetFiles(Dir, "*.tmp*"));
    }

    [Fact]
    public void AFileWithoutAFooterIsNoBundle()
    {
        foreach (var data in new[] { [], new byte[10], Elf(), Pe(), Pe(new byte[16]), Mach(true), Mach(false) })
            Assert.Null(BundleFile.Open(Write("none", data)));
    }

    [Fact]
    public void AWindowsBundleLosesTheStubsSignatureAndMayGetItsOwn()
    {
        string file = Make(Pe(new byte[24]));
        CheckContents(file, Pe());
        var raw = File.ReadAllBytes(file);
        Assert.Equal(new byte[8], raw[PeCertificateEntry..(PeCertificateEntry + 8)]);
        CheckContents(Write("signed", SignPe(raw, new byte[512])), Pe());
    }

    [Fact]
    public void AMacBundleIsSignedAgainOverItsPayload()
    {
        string file = Make(Mach(signed: true));
        using (var bundle = BundleFile.Open(file)) Assert.Equal(0x4200, bundle!.StubLength);
        using var f = new FileStream(file, FileMode.Open);
        var m = MachO.Read(f.SafeFileHandle, f.Length);
        var (at, size) = m.Signature!.Value;
        var raw = new byte[f.Length];
        f.ReadExactly(raw);
        Assert.Equal(f.Length, at + size);
        // The string table ends where the signature starts: codesign finds nothing it does not know.
        Assert.Equal(at, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(192)) + BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(196)));
        var s = raw.AsSpan((int)at);
        uint Be(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt32BigEndian(b[i..]);
        Assert.Equal(0xfade0cc0, Be(s, 0));
        var d = s[(int)Be(s, 16)..];
        Assert.Equal(0xfade0c02, Be(d, 0));
        // Ad hoc, and no longer the linker's; the identifier and the entitlements are the stub's.
        Assert.Equal(2u, Be(d, 12));
        Assert.Equal("cslinux\0"u8, d.Slice((int)Be(d, 20), 8));
        Assert.Equal(5u, Be(s, 20));
        Assert.Equal(s_entitlements, s.Slice((int)Be(s, 24), s_entitlements.Length));
        int hashes = (int)Be(d, 16), pages = (int)Be(d, 28);
        Assert.Equal(SHA256.HashData(s_entitlements), d.Slice(hashes - 5 * 32, 32));
        Assert.Equal((uint)at, Be(d, 32));
        Assert.Equal((at + 4095) / 4096, pages);
        for (int i = 0; i < pages; i++)
            Assert.Equal(SHA256.HashData(raw.AsSpan(i * 4096, (int)Math.Min(4096, at - i * 4096))), d.Slice(hashes + i * 32, 32));
    }

    [Fact]
    public void AnUnsignedMacBundleHoldsItsPayload()
    {
        string file = Make(Mach(signed: false));
        using (var bundle = BundleFile.Open(file)) Assert.Empty(bundle!.Verify());
        using var f = File.OpenHandle(file);
        Assert.Null(MachO.Read(f, RandomAccess.GetLength(f)).Signature);
    }

    [Fact]
    public void AStubMustBeACslinuxThatReadsBundles()
    {
        var other = Elf();
        other.AsSpan(500, 16).Clear();
        Assert.Contains("no cslinux executable", Assert.Throws<InvalidDataException>(() => Make(other)).Message);
        Assert.Contains("a bundle already", Assert.Throws<InvalidDataException>(() => Make(File.ReadAllBytes(Make(Elf())), "again")).Message);
        Assert.Contains("no executable of", Assert.Throws<InvalidDataException>(() => Make([.. new byte[600], .. BundleFile.Magic], "x")).Message);
        // The mark is found across the pieces the stub is read in.
        var far = Elf((1 << 20) + 100);
        far.AsSpan(500, 16).Clear();
        BundleFile.Magic.CopyTo(far.AsSpan((1 << 20) - 7));
        CheckContents(Make(far, "far"), far);
    }

    [Fact]
    public void ADamagedBundleIsRefused()
    {
        var raw = File.ReadAllBytes(Make(Elf()));
        int footer = raw.Length - 64;
        foreach (var (at, value) in new (int, long)[] { (16, 2), (24, -1), (24, long.MaxValue), (32, -1), (32, long.MaxValue), (32, raw.Length), (40, 0), (40, -5), (40, long.MaxValue) })
        {
            var bad = raw.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bad.AsSpan(footer + at), value);
            Assert.Throws<InvalidDataException>(() => BundleFile.Open(Write("bad", bad)));
        }
        // A manifest that points outside the file, and one changed since.
        string text = Encoding.Latin1.GetString(raw);
        foreach (var (from, to) in new[] { ("\"offset\":65536", "\"offset\":65537"), ("\"offset\":65536", "\"offset\":-6553"), ("\"name\":\"made\"", "\"name\":\"../x\""), ("\"options\":[]", "\"options\":7 "), ("{\"name\"", "{{name\"") })
        {
            Assert.Contains(from, text);
            Assert.Throws<InvalidDataException>(() => BundleFile.Open(Write("bad", Encoding.Latin1.GetBytes(text.Replace(from, to)))));
        }
        raw[65536 + 5000] ^= 1;
        using var changed = BundleFile.Open(Write("changed", raw));
        Assert.Equal(["image"], changed!.Verify());
    }

    [Fact]
    public async Task AMachineStartsFromTheBundlesTemplate()
    {
        string cache = Path.Combine(Dir, "templates");
        MachineConfig Config() => new() { BootTemplateDirectory = cache, ExecTimeout = TimeSpan.FromSeconds(60) };
        string file = Make(Elf(), "templated", Config());
        using var bundle = BundleFile.Open(file)!;
        Assert.Empty(bundle.Verify());
        var t = bundle.Manifest.Template!;
        using var image = bundle.OpenImage();
        for (int i = 0; i < 2; i++)
        {
            var config = Config();
            config.Image = image;
            Assert.Equal(t.Key, BootTemplates.Key(config));
            config.BundledTemplate = new BundledTemplate(t.Key, bundle.OpenTemplate);
            using var m = new Machine(config);
            Assert.True(m.StartedFromTemplate);
            _ = m.RunAsync();
            var r = await m.ExecAsync(new GuestCommand("cat", "/data/replaced"));
            Assert.Equal("new\n", r.Stdout);
        }
        // Neither making it nor using it touched the cache.
        Assert.False(Directory.Exists(cache));
    }

    // --- the command lines ---

    private ProcessStartInfo Bundle(string file, params string[] args)
    {
        var info = _cli.StartInfo(args);
        info.Environment["CSLINUX_TEST_BUNDLE"] = file;
        info.Environment["CSLINUX_CACHE"] = Path.Combine(Dir, "cache");
        info.WorkingDirectory = Dir;
        return info;
    }

    private (int Code, string Stdout, string Stderr) RunBundle(string file, params string[] args) => CliRun.Run(Bundle(file, args), "in\n");

    private string MakeByCommand(params string[] args)
    {
        string file = Path.Combine(Dir, "tool");
        var (code, _, stderr) = _cli.Run("", ["bundle", "-o", file, "--stub", Write("stub", Elf()), .. args]);
        Assert.True(code == 0, stderr);
        return file;
    }

    [Fact]
    public void ABundleRunsItsImagesProgram()
    {
        string file = MakeByCommand("-e", "SHARED=bundle", "-e", "FROM_HOST", "-e", "UNSET_ONE", _cli.TestImage(), "-w", "/tmp");
        Assert.Equal((0, "default arguments\n"), RunBundle(file) is var a ? (a.Code, a.Stdout) : default);
        var info = Bundle(file, "--cslinux", "--allow-access", "--", "echo $GREETING $SHARED $FROM_HOST ${UNSET_ONE-none}; pwd; cat; exit 3");
        info.Environment["FROM_HOST"] = "yes";
        info.Environment.Remove("UNSET_ONE");
        Assert.Equal((3, "hello bundle yes none\n/tmp\nin\n", ""), CliRun.Run(info, "in\n"));
        // The run's own options, over the bundle's.
        var own = RunBundle(file, "--cslinux", "-e", "SHARED=run", "-w", "/", "--", "echo $SHARED; pwd");
        Assert.Equal((0, "run\n/\n"), (own.Code, own.Stdout));
        // Only the first argument is cslinux's.
        var later = RunBundle(file, "echo $0", "--cslinux");
        Assert.Equal((0, "--cslinux\n"), (later.Code, later.Stdout));
        var version = RunBundle(file, "version");
        Assert.NotEqual("cslinux (devel)\n", version.Stdout);
    }

    [Fact]
    public void DefaultArgumentsAndEntrypoint()
    {
        string file = MakeByCommand("--entrypoint", "echo", _cli.TestImage(), "--", "-m", "a b");
        Assert.Equal("-m a b\n", RunBundle(file).Stdout);
        Assert.Equal("x\n", RunBundle(file, "x").Stdout);
        Assert.Equal("-m a b\n", RunBundle(file, "--cslinux", "-m", "300").Stdout);
        var info = RunBundle(file, "--cslinux", "--info").Stdout;
        Assert.Contains("--entrypoint echo", info);
        Assert.Contains("args:       -m 'a b'", info);
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", RunBundle(file, "--cslinux", "--licenses").Stdout);
        Assert.Contains("tool: ok", RunBundle(file, "--cslinux", "--verify").Stdout);
    }

    [Fact]
    public void HostDirectoriesAndVolumesAreWhereItRuns()
    {
        string file = MakeByCommand("-v", "./shared:/shared", "-v", "keep:/keep", "-u", "root", _cli.TestImage());
        var missing = RunBundle(file);
        Assert.Equal(125, missing.Code);
        Assert.Contains("./shared is not a directory", missing.Stderr);
        Assert.DoesNotContain("usage:", missing.Stderr);
        Directory.CreateDirectory(Path.Combine(Dir, "shared"));
        // A directory with a volume's name is not taken for it.
        Directory.CreateDirectory(Path.Combine(Dir, "keep"));
        File.WriteAllText(Path.Combine(Dir, "shared", "f"), "host\n");
        for (int i = 1; i <= 2; i++)
            Assert.Equal((0, "host\n" + string.Concat(Enumerable.Repeat("x\n", i))), RunBundle(file, "--cslinux", "--allow-access", "--", "cat /shared/f; echo x >> /keep/n; cat /keep/n") is var r ? (r.Code, r.Stdout) : default);
        Assert.True(File.Exists(Path.Combine(Dir, "cache", "volumes", "bundles", "tool", "keep.img")));
        // The run's directory in place of the bundle's.
        string other = Directory.CreateDirectory(Path.Combine(Dir, "other")).FullName;
        File.WriteAllText(Path.Combine(other, "f"), "other\n");
        Assert.Equal("other\n", RunBundle(file, "--cslinux", "-v", other + ":/shared", "--", "cat /shared/f").Stdout);
    }

    [Fact]
    public void ABundlesAccessToTheHostIsAskedFor()
    {
        Directory.CreateDirectory(Path.Combine(Dir, "d"));
        string file = MakeByCommand("-v", "./d:/d", "-e", "HOST_SECRET", "-e", "NOT_SET", "--allow", "example.com", "-p", "0.0.0.0:0:7000", "-p", "0:7001", "-v", "own:/own", _cli.TestImage());
        var info = Bundle(file, "echo ran");
        info.Environment["HOST_SECRET"] = "s3cret";
        var (code, stdout, stderr) = CliRun.Run(info);
        Assert.Equal((125, ""), (code, stdout));
        foreach (var line in new[] { "host directory " + Path.Combine(Dir, "d") + " -> /d (read and write)", "variable HOST_SECRET", "network: example.com", "other computers on 0.0.0.0:0", "--cslinux --allow-access" })
            Assert.Contains(line, stderr);
        foreach (var no in new[] { "s3cret", "NOT_SET", "127.0.0.1", "/own" }) Assert.DoesNotContain(no, stderr);
        // Nothing was made for a run that was refused.
        Assert.False(Directory.Exists(Path.Combine(Dir, "cache", "volumes")));
        info.Environment["CSLINUX_BUNDLE_ALLOW_ACCESS"] = "1";
        Assert.Equal((0, "ran\n"), CliRun.Run(info) is var ok ? (ok.Code, ok.Stdout) : default);
        // The run's own options are its own doing.
        string mine = MakeByCommand(_cli.TestImage());
        Assert.Equal((0, "ran\n"), RunBundle(mine, "--cslinux", "-v", Path.Combine(Dir, "d") + ":/d", "--", "echo ran") is var r ? (r.Code, r.Stdout) : default);
        // A bundle cannot allow itself.
        Assert.Equal(2, _cli.Run("", "bundle", "-o", file, "--stub", Write("stub", Elf()), _cli.TestImage(), "--allow-access").Code);
        string forged = Make(Elf(), "forged", null, "--allow-access", "-v", "./d:/d");
        Assert.Equal(125, RunBundle(forged, "true").Code);
    }

    [Fact]
    public async Task ARunsPortTakesThePlaceOfTheBundles()
    {
        static int Free()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        string file = MakeByCommand("-p", $"{((IPEndPoint)taken.LocalEndpoint).Port}:7000", _cli.TestImage());
        var busy = RunBundle(file, "true");
        Assert.Equal((125, ""), (busy.Code, busy.Stdout));
        Assert.StartsWith("cslinux: -p 127.0.0.1:", busy.Stderr);
        int port = Free();
        using var p = Process.Start(Bundle(file, "--cslinux", "-p", $"{port}:7000", "--", "echo hello | nc -l -p 7000"))!;
        string got = "";
        for (var sw = Stopwatch.StartNew(); got == "" && sw.Elapsed < TimeSpan.FromSeconds(60) && !p.HasExited; await Task.Delay(100))
        {
            try
            {
                using var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port);
                got = await new StreamReader(c.GetStream()).ReadToEndAsync();
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidOperationException) { }
        }
        if (!p.WaitForExit(TimeSpan.FromSeconds(30))) p.Kill();
        Assert.Equal("hello\n", got);
    }

    [Fact]
    public void WhatABundleCannotKeepIsRefused()
    {
        string image = _cli.TestImage(), file = Path.Combine(Dir, "tool");
        foreach (var (args, message) in new (string[], string)[]
        {
            ([image], "needs -o"),
            (["-o", file], "needs an image"),
            (["-o", file, image, "echo"], "go after --"),
            (["-o", file, image, "-c", "x"], "-c cannot be kept"),
            (["-o", file, image, "--data", "x"], "--data cannot be kept"),
            (["-o", file, image, "-t"], "-t is not needed"),
            (["-o", file, image, "-p", "x"], "--publish"),
            (["-o", file, image, "--frob"], "unknown argument --frob"),
            (["-o", file, image, "--name", "a/b"], "name 'a/b'"),
            (["-o", file, image], "not a native executable"),
        })
        {
            var (code, _, stderr) = _cli.Run("", ["bundle", .. args]);
            Assert.True(code == 2 && stderr.Contains(message, StringComparison.Ordinal), $"{string.Join(' ', args)}: {code} {stderr[..Math.Min(300, stderr.Length)]}");
            Assert.False(File.Exists(file));
        }
        string made = MakeByCommand(image);
        foreach (var args in new string[][] { ["--cslinux", "-c", "x"], ["--cslinux", "--image", "alpine"], ["--cslinux", "echo"], ["--cslinux", "-m"], ["--cslinux", "--frob"] })
        {
            var (code, stdout, _) = RunBundle(made, args);
            Assert.True(code == 125 && stdout == "", string.Join(' ', args));
        }
    }

    [Fact]
    public void WhatIsLostAndUnpublishedIsSaid()
    {
        string layout = OciKit.LayoutOf(OciKit.NewDir(Dir, "layout-"), OciKit.Build(OciKit.Config(section: new System.Text.Json.Nodes.JsonObject
        {
            ["Cmd"] = new System.Text.Json.Nodes.JsonArray("x"),
            ["ExposedPorts"] = new System.Text.Json.Nodes.JsonObject { ["80/tcp"] = new System.Text.Json.Nodes.JsonObject(), ["53/udp"] = new System.Text.Json.Nodes.JsonObject() },
            ["Volumes"] = new System.Text.Json.Nodes.JsonObject { ["/var/data"] = new System.Text.Json.Nodes.JsonObject() },
        }), OciKit.Layer(OciKit.File("f", "x"))));
        string Said(params string[] options) => _cli.Run("", ["bundle", "-o", Path.Combine(Dir, "tool"), "--stub", Write("stub", Elf()), layout, .. options]).Stdout;
        string all = Said();
        Assert.Contains("/var/data is lost", all);
        Assert.Contains("80/tcp is not published", all);
        Assert.Contains("53/udp is not published", all);
        // A multi-letter volume name: a single letter followed by ':' is a drive on Windows, where
        // BindSpec.Split (rightly) reads "d:/var/data" as a bare host path with no guest target.
        string none = Said("-p", "8080:80", "-p", "5353:53/udp", "-v", "store:/var/data", "-v", ".:/work");
        Assert.DoesNotContain("is lost", none);
        Assert.DoesNotContain("not published", none);
        Assert.Contains("asks to mount the host's . at /work", none);
    }
}
