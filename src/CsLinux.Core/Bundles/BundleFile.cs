using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using CsLinux.Oci;
using Microsoft.Win32.SafeHandles;

namespace CsLinux.Bundles;

/// <summary>
/// A bundle: cslinux's own executable with an image after it, in one file (<c>cslinux bundle</c>).
/// </summary>
/// <remarks>
/// <code>
/// the stub       cslinux for the target system
/// the image      converted (erofs and its configuration), from a multiple of 64 KiB
/// the template   a saved boot of the bundle's machine, from a multiple of 64 KiB (optional)
/// the manifest   JSON, from a multiple of 16
/// the footer     64 bytes, its end at a multiple of 16
/// (a signature the system's tools append: Authenticode's table, or Mach-O's signature)
/// </code>
/// Nothing is unpacked: the image is read, and the template mapped, at its offset of the file. Every
/// number here comes from a file anyone may have written, so each is checked before it is used.
/// </remarks>
internal sealed class BundleFile : IDisposable
{
    public const int FooterLength = 64;
    public const int Format = 1;
    /// <summary>Sections start at its multiples: a host page (4, 16 or 64 KiB) divides it, so a template can be mapped.</summary>
    public const long SectionAlign = 65536;
    private const int MaxManifest = 1 << 20;

    /// <summary>
    /// The footer's first 16 bytes. A stub is recognized by having them too: an executable without
    /// this code would ignore what follows it.
    /// </summary>
    public static ReadOnlySpan<byte> Magic => MagicBytes;
    // Not a constant the compiler may fold into comparisons: the bytes must be in the executable.
    private static readonly byte[] MagicBytes = "cslinux-bundle\n\0"u8.ToArray();

    private readonly FileStream _file;

    private BundleFile(FileStream file, long stubLength, BundleManifest manifest)
    {
        _file = file;
        StubLength = stubLength;
        Manifest = manifest;
    }

    /// <summary>The length of the executable in front of the payload.</summary>
    public long StubLength { get; }
    public BundleManifest Manifest { get; }
    public long Length => _file.Length;

    public void Dispose() => _file.Dispose();

    /// <summary>The bundle in an executable's file, or null when it is no bundle.</summary>
    /// <exception cref="InvalidDataException">It is a bundle, and damaged.</exception>
    public static BundleFile? Open(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16);
        try
        {
            var bundle = Read(file);
            if (bundle is null) file.Dispose();
            return bundle;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static BundleFile? Read(FileStream file)
    {
        var handle = file.SafeFileHandle;
        long end = file.Length;
        Span<byte> footer = stackalloc byte[FooterLength];
        if (!ReadFooter(handle, end, footer))
        {
            // A signed bundle's signature is after its footer; the executable's headers say where.
            end = Executable.SignatureOffset(handle, end);
            if (end == 0 || !ReadFooter(handle, end, footer)) return null;
        }
        uint format = BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]);
        if (format != Format) throw new InvalidDataException($"a bundle of format {format}, this cslinux reads {Format}");
        long stub = BinaryPrimitives.ReadInt64LittleEndian(footer[24..]);
        long at = BinaryPrimitives.ReadInt64LittleEndian(footer[32..]);
        long length = BinaryPrimitives.ReadInt64LittleEndian(footer[40..]);
        long payloadEnd = end - FooterLength;
        if (length is <= 0 or > MaxManifest || at < 0 || at > payloadEnd - length || stub < 0 || stub > at)
            throw new InvalidDataException("the bundle is damaged: its footer points outside it");
        var raw = new byte[length];
        ReadAll(handle, raw, at);
        BundleManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(raw, BundleJson.Default.BundleManifest) ?? throw new InvalidDataException("the bundle is damaged: it has no manifest");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"the bundle is damaged: its manifest cannot be read: {e.Message}", e);
        }
        if (manifest.Name is null || !Volume.IsName(manifest.Name) || manifest.Image is null || manifest.MadeBy is null || manifest.Created is null
            || manifest.Options is null || manifest.Options.Contains(null!) || manifest.Args is null || manifest.Args.Contains(null!))
            throw new InvalidDataException("the bundle is damaged: its manifest is not complete");
        CheckSection(manifest.ImageFile, "image");
        if (manifest.Template is { } t)
        {
            CheckSection(t, "template");
            if (t.Key is null) throw new InvalidDataException("the bundle is damaged: its manifest is not complete");
        }
        return new BundleFile(file, stub, manifest);

        void CheckSection(BundleSection? s, string what)
        {
            if (s is null || s.Sha256 is null || s.Length <= 0 || s.Offset < stub || s.Offset % SectionAlign != 0 || s.Offset > at - s.Length)
                throw new InvalidDataException($"the bundle is damaged: its {what} is not inside it");
        }
    }

    private static bool ReadFooter(SafeFileHandle file, long end, Span<byte> footer)
        => end >= FooterLength && RandomAccess.Read(file, footer, end - FooterLength) == FooterLength && footer.StartsWith(Magic);

    private static void ReadAll(SafeFileHandle file, Span<byte> buffer, long at)
    {
        while (buffer.Length > 0)
        {
            int n = RandomAccess.Read(file, buffer, at);
            if (n <= 0) throw new EndOfStreamException("the bundle is cut short");
            buffer = buffer[n..];
            at += n;
        }
    }

    public static void WriteFooter(Span<byte> footer, long stubLength, long manifestOffset, long manifestLength)
    {
        footer.Clear();
        Magic.CopyTo(footer);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[16..], Format);
        BinaryPrimitives.WriteInt64LittleEndian(footer[24..], stubLength);
        BinaryPrimitives.WriteInt64LittleEndian(footer[32..], manifestOffset);
        BinaryPrimitives.WriteInt64LittleEndian(footer[40..], manifestLength);
    }

    /// <summary>The bundle's image, read in place: valid as long as the bundle is open.</summary>
    public OciImage OpenImage() => OciImage.Read(_file.SafeFileHandle, Manifest.ImageFile.Offset, Manifest.ImageFile.Length);

    /// <summary>The bundle's template, its memory mapped from the bundle's file.</summary>
    public MachineSnapshot OpenTemplate()
    {
        var t = Manifest.Template ?? throw new InvalidOperationException("the bundle has no template");
        // A handle of its own position; the snapshot keeps it.
        return BootTemplates.Read(_file, _file.Name, t.Offset, t.Length);
    }

    /// <summary>Checks the sections against the digests in the manifest; returns what does not match.</summary>
    public IReadOnlyList<string> Verify()
    {
        var bad = new List<string>();
        Check(Manifest.ImageFile, "image");
        if (Manifest.Template is { } t) Check(t, "template");
        return bad;

        void Check(BundleSection s, string what)
        {
            if (!Hash(_file.SafeFileHandle, s.Offset, s.Length).Equals(s.Sha256, StringComparison.OrdinalIgnoreCase)) bad.Add(what);
        }
    }

    public static string Hash(SafeFileHandle file, long offset, long length)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        while (length > 0)
        {
            int n = (int)Math.Min(buffer.Length, length);
            ReadAll(file, buffer.AsSpan(0, n), offset);
            sha.AppendData(buffer, 0, n);
            offset += n;
            length -= n;
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}
