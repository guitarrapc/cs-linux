using System.Security.Cryptography;

namespace CsLinux;

/// <summary>
/// The distribution images that unkernel publishes with the release the kernel comes from
/// (its <c>distros.json</c>): Alpine and Debian, downloaded once on first use, checked against
/// pinned digests and kept in the user's cache directory (CSLINUX_CACHE overrides it), as
/// <c>npx unkernel --distro debian</c> does.
/// </summary>
public static class Distros
{
    /// <summary>The unkernel release the images come from: the kernel's own.</summary>
    public const string Release = "v0.3.0-261207-8a09fc1";

    private static readonly (string Name, string File, long Size, string Sha256)[] s_images =
    [
        ("alpine", "alpine.erofs", 4046848, "8ed3ab20d0e2124f5e77d530c72688c4d2bdd0e092e1febac06e3379dff5cc23"),
        ("debian", "debian.erofs", 77791232, "3287d779063081d036e1e616ef0b41c601736ad46ad778ad048644a26eaa7450"),
    ];

    /// <summary>The names of the images: alpine, debian.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. s_images.Select(i => i.Name)];

    /// <summary>Whether <paramref name="name"/> names one of the images.</summary>
    public static bool IsName(string name) => s_images.Any(i => i.Name == name);

    /// <summary>The directory the images are cached in.</summary>
    public static string CacheDirectory
    {
        get
        {
            string root = Environment.GetEnvironmentVariable("CSLINUX_CACHE") is { Length: > 0 } c
                ? c
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "cslinux");
            return Path.Combine(root, "distros", Release);
        }
    }

    /// <summary>
    /// The path of the named image in the cache, downloaded first if it is not there (a download
    /// is checked against the pinned digest before it takes the image's place). <paramref name="downloading"/> is told the file name and its
    /// size before a download starts.
    /// </summary>
    /// <exception cref="ArgumentException">No image has that name.</exception>
    /// <exception cref="InvalidDataException">The download's size or digest is not the pinned one.</exception>
    public static async Task<string> FetchAsync(string name, Action<string, long>? downloading = null, CancellationToken cancellationToken = default)
    {
        var (_, file, size, sha) = s_images.FirstOrDefault(i => i.Name == name);
        if (file is null) throw new ArgumentException($"no distribution named {name} (there are {string.Join(", ", Names)})", nameof(name));
        string dir = CacheDirectory, path = Path.Combine(dir, file);
        if (File.Exists(path) && new FileInfo(path).Length == size) return path;
        downloading?.Invoke(file, size);
        Directory.CreateDirectory(dir);
        string tmp = path + $".{Environment.ProcessId}.download";
        try
        {
            using (var http = new HttpClient())
            using (var response = await http.GetAsync($"https://github.com/pithings/unkernel/releases/download/{Release}/{file}", HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = File.Create(tmp);
                await body.CopyToAsync(output, cancellationToken);
            }
            long got = new FileInfo(tmp).Length;
            if (got != size) throw new InvalidDataException($"{file} from unkernel {Release} has {got} bytes, expected {size}");
            string digest = await DigestAsync(tmp, cancellationToken);
            if (digest != sha) throw new InvalidDataException($"{file} from unkernel {Release} has digest {digest}, expected {sha}");
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    private static async Task<string> DigestAsync(string path, CancellationToken ct)
    {
        await using var f = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
    }
}
