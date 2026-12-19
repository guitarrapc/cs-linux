namespace CsLinux.Cli;

/// <summary>The values of cslinux's options, parsed (the tests call these as go-linux's call its parsers).</summary>
internal static class CliArgs
{
    /// <summary>Parses <c>host[:port]</c> or <c>*</c>; an IPv6 address or prefix goes in brackets with a port.</summary>
    internal static CsLinux.NetworkRule ParseRule(string option, string spec, bool allowPrivate)
    {
        string host = spec;
        int[] ports = [];
        int colon = spec.LastIndexOf(':');
        bool bracketed = spec.StartsWith('[');
        // A port without a host (":443") is no rule.
        if (colon == 0) throw new ArgumentException($"{option} {spec}: want HOST[:PORT] or *");
        if (colon > 0 && (bracketed ? spec[colon - 1] == ']' : spec.IndexOf(':') == colon))
        {
            if (!int.TryParse(spec.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
                throw new ArgumentException($"{option} {spec}: want HOST[:PORT] or *");
            host = spec[..colon];
            ports = [port];
        }
        host = host.Trim('[', ']');
        try
        {
            return new CsLinux.NetworkRule(host, ports) { AllowPrivateIP = allowPrivate };
        }
        catch (ArgumentException e)
        {
            throw new ArgumentException($"{option} {spec}: {e.Message}");
        }
    }

    /// <summary>An HTTP proxy's URL: http://[user:password@]host[:port].</summary>
    internal static Uri ParseProxy(string spec)
    {
        if (!Uri.TryCreate(spec.Contains("://") ? spec : "http://" + spec, UriKind.Absolute, out var u) || u.Scheme != "http" || u.Host.Length == 0)
            throw new FormatException($"--proxy {spec}: want http://host:port");
        return u;
    }

    /// <summary>[ip:]port, the address a server listens on (127.0.0.1 without an ip).</summary>
    internal static System.Net.IPEndPoint ParseListen(string spec)
    {
        int colon = spec.LastIndexOf(':');
        var ip = System.Net.IPAddress.Loopback;
        if (colon >= 0 && !System.Net.IPAddress.TryParse(spec[..colon].Trim('[', ']'), out ip!))
            throw new FormatException($"--display-listen {spec}: not an address");
        if (!ushort.TryParse(spec.AsSpan(colon + 1), out ushort port)) throw new FormatException($"--display-listen {spec}: not a port");
        return new System.Net.IPEndPoint(ip, port);
    }

    /// <summary>Parses <c>host:guest[:ro]</c>; the host path may hold colons itself (C:\dir).</summary>
    // -v's value: a host directory (a Mount), or a volume (a disk of its own): a name, kept in
    // Volume.Directory, or a file (*.img, or one that exists).
    internal static object ParseVolume(string v)
    {
        // As docker's: the host part ends at the first colon past a drive's (C:\dir), then the guest
        // path, then ro or rw.
        if (!BindSpec.Split(v, out string source, out var parts) || source == "" || parts.Length > 2 || !parts[0].StartsWith('/')
            || (parts.Length == 2 && parts[1] is not ("ro" or "rw")))
            throw new ArgumentException($"expected <host>:<guest>[:ro] or <volume>:<guest>[:ro], got '{v}'");
        string guest = parts[0];
        bool readOnly = parts.Length == 2 && parts[1] == "ro";
        if (Volume.IsName(source) && !Directory.Exists(source) && !File.Exists(source) && !source.EndsWith(".img", StringComparison.Ordinal))
            return Volume.Named(source, guest, readOnly);
        if (File.Exists(source) || source.EndsWith(".img", StringComparison.Ordinal)) return new Volume(source, guest, readOnly);
        string host = Path.GetFullPath(source);
        if (!Directory.Exists(host)) throw new ArgumentException($"--volume: {source} is not a directory");
        return new Mount(host, guest, readOnly);
    }

    /// <summary>Parses <c>[ip:]hostport:guestport[/udp]</c>.</summary>
    internal static (string, System.Net.IPEndPoint, string) ParsePublish(string spec)
    {
        string v = spec, network = "tcp";
        int slash = v.LastIndexOf('/');
        if (slash >= 0)
        {
            network = v[(slash + 1)..];
            v = v[..slash];
            if (network is not ("tcp" or "udp")) throw new ArgumentException($"--publish: {spec}: the protocol is tcp or udp");
        }
        int i = v.LastIndexOf(':');
        if (i <= 0) throw new ArgumentException($"--publish: expected [ip:]hostport:guestport, got '{v}'");
        string guestPort = v[(i + 1)..], rest = v[..i];
        int j = rest.LastIndexOf(':');
        string ip = j < 0 ? "127.0.0.1" : rest[..j].Trim('[', ']');
        string hostPort = j < 0 ? rest : rest[(j + 1)..];
        if (!ushort.TryParse(guestPort, out ushort gp) || gp == 0 || !ushort.TryParse(hostPort, out ushort hp))
            throw new ArgumentException($"--publish: bad port in '{v}'");
        return (network, new System.Net.IPEndPoint(System.Net.IPAddress.Parse(ip), hp), "127.0.0.1:" + gp);
    }

    /// <summary>
    /// Splits <c>from:to</c> at the colon that ends or starts the guest path: the host path may hold
    /// colons itself (C:\dir), so --put splits at the last colon and --get at the first.
    /// </summary>
    internal static (string, string) SplitPair(string v, bool hostFirst)
    {
        int i = hostFirst ? v.LastIndexOf(':') : v.IndexOf(':');
        if (i <= 0 || i == v.Length - 1) throw new ArgumentException($"expected <from>:<to>, got '{v}'");
        return (v[..i], v[(i + 1)..]);
    }
}
