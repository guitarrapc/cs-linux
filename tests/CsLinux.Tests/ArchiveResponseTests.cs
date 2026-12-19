using System.Text;
using CsLinux.Engine;
using Xunit;

namespace CsLinux.Tests;

/// <summary>
/// The archive of a docker cp download goes to the client with each write, needing no machine:
/// the guest may not write again until the client has read what came before.
/// </summary>
public sealed class ArchiveResponseTests
{
    [Fact]
    public void EachWriteReachesTheClientOverABufferedConnection()
    {
        var wire = new MemoryStream();
        // A connection that keeps what is written until it is flushed, with room for all of it.
        using var connection = new BufferedStream(wire, 1 << 20);
        using var archive = new DockerEngine.ArchiveResponse(new HttpResponse(connection));

        // A large piece, then a small one that fits in the buffer: the shape of the hang seen in
        // go-linux's CI, where the small tail stayed on the server.
        archive.Write(new byte[32 << 10]);
        archive.Write("last file"u8);

        string sent = Encoding.ASCII.GetString(wire.ToArray());
        Assert.StartsWith("HTTP/1.1 200", sent);
        Assert.EndsWith("9\r\nlast file\r\n", sent);
        Assert.True(archive.Started);
    }
}
