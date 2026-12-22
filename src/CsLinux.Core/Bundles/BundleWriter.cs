using System.Text.Json;
using CsLinux.Oci;

namespace CsLinux.Bundles;

/// <summary>Makes a <see cref="BundleFile"/> of a cslinux executable and an image.</summary>
internal static class BundleWriter
{
    /// <summary>
    /// Writes the bundle at <paramref name="output"/> (in its place at once, or not at all).
    /// The manifest's sections are filled in.
    /// </summary>
    /// <param name="stub">The cslinux executable, of the system the bundle is for.</param>
    /// <param name="template">The machine to carry a boot template of, or null; its image is <paramref name="image"/>.</param>
    public static void Write(string output, string stub, OciImage image, BundleManifest manifest, MachineConfig? template)
    {
        string full = Path.GetFullPath(output), temp = full + ".tmp" + Environment.ProcessId;
        try
        {
            using (var f = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            {
                long stubLength;
                ExecutableKind kind;
                using (var s = new FileStream(stub, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    CheckStub(s);
                    s.Position = 0;
                    s.CopyTo(f);
                    f.Flush();
                }
                var mach = PrepareStub(f, out kind);
                stubLength = f.Length;

                manifest.ImageFile = new BundleSection();
                Section(f, manifest.ImageFile, () => image.WriteTo(f));
                manifest.Template = null;
                if (template is not null && BootTemplates.Key(template) is { } key)
                {
                    var snapshot = BootTemplates.Make(template);
                    manifest.Template = new BundleTemplate { Key = key };
                    Section(f, manifest.Template, () => BootTemplates.Write(f, snapshot));
                }

                long at = Pad(f, 16);
                var json = JsonSerializer.SerializeToUtf8Bytes(manifest, BundleJson.Default.BundleManifest);
                f.Write(json);
                Pad(f, 16);
                Span<byte> footer = stackalloc byte[BundleFile.FooterLength];
                BundleFile.WriteFooter(footer, stubLength, at, json.Length);
                f.Write(footer);
                f.Flush();
                // Windows' loader takes no executable file of 4 GiB or more.
                if (kind == ExecutableKind.Pe && f.Length > uint.MaxValue) throw new InvalidDataException("a Windows executable cannot be larger than 4 GiB");
                mach?.Sign(f);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, (UnixFileMode)0b111_101_101);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Checks that an executable is a cslinux that reads bundles, and not one itself.</summary>
    private static void CheckStub(FileStream stub)
    {
        using (var made = BundleFile.Open(stub.Name))
            if (made is not null) throw new InvalidDataException($"{stub.Name} is a bundle already: a bundle is made of cslinux itself");
        // The footer's mark is in every cslinux that looks for one.
        var buffer = new byte[1 << 20];
        int kept = 0, n;
        int mark = BundleFile.Magic.Length;
        stub.Position = 0;
        while ((n = stub.Read(buffer, kept, buffer.Length - kept)) > 0)
        {
            int have = kept + n;
            if (buffer.AsSpan(0, have).IndexOf(BundleFile.Magic) >= 0) return;
            kept = Math.Min(have, mark - 1);
            buffer.AsSpan(have - kept, kept).CopyTo(buffer);
        }
        throw new InvalidDataException($"{stub.Name} is no cslinux executable that can be a bundle (it needs a NativeAOT build of a version with `cslinux bundle`)");
    }

    /// <summary>Takes a signature off the stub in <paramref name="f"/>, which the payload is to follow.</summary>
    private static MachO? PrepareStub(FileStream f, out ExecutableKind kind)
    {
        var head = new byte[4];
        RandomAccess.Read(f.SafeFileHandle, head, 0);
        kind = Executable.KindOf(head);
        switch (kind)
        {
            case ExecutableKind.Elf:
                return null;
            case ExecutableKind.Pe:
                var (entry, offset, _) = Executable.CertificateTable(f.SafeFileHandle, f.Length);
                if (offset > 0)
                {
                    RandomAccess.Write(f.SafeFileHandle, new byte[8], entry);
                    f.SetLength(offset);
                }
                f.Position = f.Length;
                return null;
            case ExecutableKind.MachO:
                var m = MachO.Read(f.SafeFileHandle, f.Length);
                m.RemoveSignature(f);
                f.Position = f.Length;
                return m;
            default:
                throw new InvalidDataException("the stub is no executable of Linux, Windows or macOS");
        }
    }

    private static void Section(FileStream f, BundleSection s, Action write)
    {
        s.Offset = Pad(f, BundleFile.SectionAlign);
        write();
        f.Flush();
        f.Position = f.Length;
        s.Length = f.Length - s.Offset;
        s.Sha256 = BundleFile.Hash(f.SafeFileHandle, s.Offset, s.Length);
    }

    private static long Pad(FileStream f, long align)
    {
        long at = (f.Length + align - 1) / align * align;
        f.SetLength(at);
        f.Position = at;
        return at;
    }
}
