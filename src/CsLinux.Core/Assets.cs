using System.IO.Compression;

namespace CsLinux;

/// <summary>
/// The files the library embeds (the guest's end of host programs, the display viewer's scripts),
/// which the build embeds deflated (CsLinux.Core.csproj, CompressedAsset) to keep the binary small.
/// </summary>
internal static class Assets
{
    /// <summary>The embedded file named <paramref name="name"/>, inflated.</summary>
    public static byte[] Read(string name)
    {
        using var s = typeof(Assets).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"embedded resource {name} is missing");
        using var inflate = new DeflateStream(s, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        inflate.CopyTo(ms);
        return ms.ToArray();
    }
}
