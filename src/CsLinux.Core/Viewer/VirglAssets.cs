using System.Security.Cryptography;

namespace CsLinux.Viewer;

/// <summary>
/// unkernel's GL renderer for the page (virglrenderer compiled to wasm: virgl.mjs and virgl.wasm,
/// MIT), from the unkernel release the kernel comes from, downloaded once on first use, checked
/// against pinned digests and kept in the user's cache directory (CSLINUX_CACHE overrides it).
/// </summary>
internal static class VirglAssets
{
    private const string Release = "v0.3.0-261207-8a09fc1";
    private static readonly (string Name, string Sha256)[] s_files =
    [
        ("virgl.mjs", "ab244c6bbd34b22a36a3042b01acb92412d109ef7f6ca61c41abc1b2d8276115"),
        ("virgl.wasm", "8d0fa5ff9ac7c9360f82fd3d88b530e2d9510076d0d6fef0a7ff2cb344d35979"),
    ];
    private static readonly SemaphoreSlim s_lock = new(1, 1);

    public static bool Serves(string name) => s_files.Any(f => f.Name == name);

    private static string Dir()
    {
        string root = Environment.GetEnvironmentVariable("CSLINUX_CACHE") is { Length: > 0 } c
            ? c
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "cslinux");
        return Path.Combine(root, "virgl", Release);
    }

    /// <summary>The file's bytes, downloaded first if they are not cached.</summary>
    public static async Task<byte[]> GetAsync(string name, CancellationToken ct)
    {
        var (file, sha) = s_files.First(f => f.Name == name);
        string path = Path.Combine(Dir(), file);
        if (File.Exists(path))
        {
            var cached = await File.ReadAllBytesAsync(path, ct);
            if (Convert.ToHexStringLower(SHA256.HashData(cached)) == sha) return cached;
        }
        await s_lock.WaitAsync(ct);
        try
        {
            using var http = new HttpClient();
            var bytes = await http.GetByteArrayAsync($"https://github.com/pithings/unkernel/releases/download/{Release}/{file}", ct);
            string got = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (got != sha) throw new InvalidDataException($"{file} from unkernel {Release} has digest {got}, expected {sha}");
            Directory.CreateDirectory(Dir());
            string tmp = path + ".download";
            await File.WriteAllBytesAsync(tmp, bytes, ct);
            File.Move(tmp, path, overwrite: true);
            return bytes;
        }
        finally
        {
            s_lock.Release();
        }
    }
}
