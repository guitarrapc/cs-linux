namespace CsLinux;

/// <summary>
/// Reads the host directory of a bind as docker writes one: <c>HOSTDIR:PATH[:OPTIONS]</c>. A port of
/// go-linux's internal/bindspec (MIT, Copyright (c) Masaaki Goshima).
/// </summary>
internal static class BindSpec
{
    /// <summary>
    /// Cuts spec at the colon that ends the host directory, and the rest at its colons. That colon
    /// is the first one after the drive's of a path that starts with a drive (C:\dir, \\?\C:\dir on
    /// Windows): no other part of a host directory's path has one of its own, as no share of the
    /// host's (\\host\share) has one in its name. It is false for a spec without that colon.
    /// </summary>
    public static bool Split(string spec, out string host, out string[] rest) => Split(spec, OperatingSystem.IsWindows(), out host, out rest);

    internal static bool Split(string spec, bool windows, out string host, out string[] rest)
    {
        int start = windows ? DriveEnd(spec) : 0;
        int end = spec.IndexOf(':', start);
        if (end < 0)
        {
            (host, rest) = ("", []);
            return false;
        }
        (host, rest) = (spec[..end], spec[(end + 1)..].Split(':'));
        return true;
    }

    // The length of the drive spec starts with (C:, \\?\C:), or 0 for a spec that starts with none:
    // a colon is a drive's only after a letter alone or a device path's prefix.
    private static int DriveEnd(string spec)
    {
        foreach (var prefix in (ReadOnlySpan<string>)["", @"\\?\", @"\\.\", @"\??\"])
        {
            if (spec.Length < prefix.Length + 2) continue;
            if (!spec[..prefix.Length].Replace('/', '\\').Equals(prefix, StringComparison.Ordinal)) continue;
            if (char.IsAsciiLetter(spec[prefix.Length]) && spec[prefix.Length + 1] == ':') return prefix.Length + 2;
        }
        return 0;
    }
}
