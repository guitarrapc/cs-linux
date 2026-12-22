using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CsLinux.Bundles;

namespace CsLinux.Cli;

/// <summary>
/// What a bundle's own options take of the computer it runs on, which whoever runs it is asked about:
/// they may not be who made it. The options a run gives itself are its own doing.
/// </summary>
internal static class BundleAccess
{
    public const string Option = "--allow-access";
    private const string Variable = "CSLINUX_BUNDLE_ALLOW_ACCESS";

    /// <summary>The accesses, a line each; a server on this computer alone (127.0.0.1) is none.</summary>
    public static List<string> List(BundleRun bundle, IEnumerable<Mount> mounts, IEnumerable<Volume> volumes, IEnumerable<string> variables,
        IEnumerable<string> allow, bool allowPrivate, IEnumerable<System.Net.IPEndPoint> listens)
    {
        var lines = new List<string>();
        foreach (var m in mounts) lines.Add($"host directory {m.HostPath} -> {m.GuestPath} ({(m.ReadOnly ? "read-only" : "read and write")})");
        foreach (var v in volumes)
            if (Path.GetDirectoryName(v.Path) != Path.GetFullPath(bundle.VolumeDirectory))
                lines.Add($"host file {v.Path} -> {v.GuestPath} ({(v.ReadOnly ? "read-only" : "read and write")})");
        foreach (var e in variables) lines.Add($"environment variable {e}");
        foreach (var a in allow) lines.Add($"network: {(a == "*" ? "every host" : a)}{(allowPrivate ? ", private and loopback addresses included" : "")}");
        foreach (var l in listens)
            if (!System.Net.IPAddress.IsLoopback(l.Address)) lines.Add($"accept connections from other computers on {l}");
        // From a file anyone may have written, to a terminal: no control characters.
        return [.. lines.Select(l => string.Concat(l.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '?' : c)))];
    }

    /// <summary>Returns when the accesses are allowed: by the run, by an earlier "always", or by an answer on the terminal.</summary>
    /// <exception cref="IOException">They are not.</exception>
    public static void Require(BundleRun bundle, bool given, List<string> accesses)
    {
        if (accesses.Count == 0 || given || Environment.GetEnvironmentVariable(Variable) == "1") return;
        // An "always" is for this bundle with these accesses: another directory it is run in is asked about.
        string record = Path.Combine(Path.GetDirectoryName(Volume.Directory)!, "bundles-allowed", Key(bundle.File.Manifest, accesses));
        if (File.Exists(record)) return;
        string list = string.Concat(accesses.Select(a => "  " + a + "\n"));
        if (Console.IsInputRedirected || Console.IsErrorRedirected)
            throw new IOException($"{bundle.Name} asks for access to this computer:\n{list}Allow it with {BundleRun.Word} {Option} as the first arguments, or {Variable}=1");
        Console.Error.Write($"{bundle.Name} asks for access to this computer:\n{list}Allow? [y]es, [a]lways, [N]o: ");
        switch (Console.ReadLine()?.Trim().ToLowerInvariant())
        {
            case "y" or "yes":
                return;
            case "a" or "always":
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(record)!);
                    File.WriteAllText(record, bundle.Name + "\n" + list);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"cslinux: this answer could not be kept: {e.Message}");
                }
                return;
            default:
                throw new IOException("not allowed");
        }
    }

    private static string Key(BundleManifest manifest, List<string> accesses)
    {
        byte[] text = [.. JsonSerializer.SerializeToUtf8Bytes(manifest, BundleJson.Default.BundleManifest), 0, .. Encoding.UTF8.GetBytes(string.Join('\n', accesses))];
        return Convert.ToHexStringLower(SHA256.HashData(text));
    }
}
