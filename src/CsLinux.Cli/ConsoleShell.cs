using System.Globalization;
using System.Text;

/// <summary>
/// The console's shell ends the machine when it exits. The base initramfs's init respawns it
/// (<c>hvc0::respawn:-/bin/sh</c>), so <c>exit</c> and Ctrl-D only gave a new prompt; cslinux
/// appends to the initramfs an /etc/inittab that runs the shell once and then powers off.
/// </summary>
static class ConsoleShell
{
    private const string Respawn = "hvc0::respawn:-/bin/sh\n";
    private const string Once = "hvc0::once:/bin/sh -c '/bin/sh -l; exec /bin/poweroff'\n";

    /// <summary>
    /// The initramfs with the console's shell run once, or null when its /etc/inittab does not
    /// respawn the shell as expected (then the initramfs is left as it is).
    /// </summary>
    public static byte[]? EndOnExit(byte[] initrd)
    {
        string? inittab = ReadFile(initrd, "etc/inittab");
        if (inittab is null || !inittab.Contains(Respawn, StringComparison.Ordinal)) return null;
        // The kernel unpacks archives one after another (each starting on 4 bytes); a later file
        // of the same name replaces the earlier one.
        var archive = new MemoryStream();
        archive.Write(initrd);
        Pad(archive);
        WriteEntry(archive, "etc/inittab", 0x81A4 /* regular file, 0644 */, Encoding.ASCII.GetBytes(inittab.Replace(Respawn, Once, StringComparison.Ordinal)));
        WriteEntry(archive, "TRAILER!!!", 0, []);
        return archive.ToArray();
    }

    /// <summary>A regular file of an uncompressed newc archive, as text, or null.</summary>
    private static string? ReadFile(byte[] cpio, string name)
    {
        int pos = 0;
        while (pos + 110 <= cpio.Length && cpio.AsSpan(pos, 6).SequenceEqual("070701"u8))
        {
            int Field(int i) => int.Parse(Encoding.ASCII.GetString(cpio, pos + 6 + i * 8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            int mode = Field(1), size = Field(6), nameSize = Field(11);
            string entry = Encoding.ASCII.GetString(cpio, pos + 110, nameSize - 1);
            int data = Align(pos + 110 + nameSize);
            if (entry == "TRAILER!!!") return null;
            if (entry == name && (mode & 0xF000) == 0x8000 && data + size <= cpio.Length) return Encoding.ASCII.GetString(cpio, data, size);
            pos = Align(data + size);
        }
        return null;
    }

    private static void WriteEntry(MemoryStream s, string name, int mode, byte[] data)
    {
        int[] fields = [0, mode, 0, 0, 1, 0, data.Length, 0, 0, 0, 0, name.Length + 1, 0];
        var header = new StringBuilder("070701");
        foreach (int f in fields) header.Append(f.ToString("X8", CultureInfo.InvariantCulture));
        s.Write(Encoding.ASCII.GetBytes(header.ToString()));
        s.Write(Encoding.ASCII.GetBytes(name));
        s.WriteByte(0);
        Pad(s);
        s.Write(data);
        Pad(s);
    }

    private static int Align(int n) => (n + 3) & ~3;

    private static void Pad(MemoryStream s)
    {
        while (s.Length % 4 != 0) s.WriteByte(0);
    }
}
