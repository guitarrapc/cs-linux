namespace CsLinux;

// Files of the guest, carried by programs of its base system (busybox tar and cat) over the
// session service: no helper of the host's needs to be installed in the guest.
public sealed partial class Machine
{
    /// <summary>
    /// Unpacks a tar archive into a directory of the guest, as <c>docker cp</c> does into a
    /// container: the directory is made if it is missing, and the files keep the modes, owners
    /// and times the archive has. The files are written by root.
    /// </summary>
    public Task CopyToAsync(string guestDir, Stream tarArchive, CancellationToken cancellationToken = default)
    {
        CheckPath(guestDir);
        return RunFileCommandAsync($"copy to {guestDir}",
            new GuestCommand("sh", "-c", "mkdir -p -- \"$1\" && exec tar -x -f - -C \"$1\"", "sh", guestDir) { User = "root", Scope = GuestScope.Root },
            tarArchive, null, cancellationToken);
    }

    /// <summary>
    /// Writes a file of the guest, or a directory with everything in it, as a tar archive, as
    /// <c>docker cp</c> does from a container: the archive holds it under its own name.
    /// </summary>
    public Task CopyFromAsync(string guestPath, Stream tarArchive, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        return RunFileCommandAsync($"copy from {guestPath}",
            new GuestCommand("sh", "-c", "[ -e \"$1\" ] || [ -L \"$1\" ] || { echo \"$1: No such file or directory\" >&2; exit 2; }; exec tar -c -f - -C \"$(dirname -- \"$1\")\" -- \"$(basename -- \"$1\")\"", "sh", guestPath) { User = "root", Scope = GuestScope.Root },
            null, tarArchive, cancellationToken);
    }

    /// <summary>Writes a file of the guest (made or truncated), and its parent directories as needed.</summary>
    public Task WriteFileAsync(string guestPath, Stream content, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        return RunFileCommandAsync($"write {guestPath}",
            new GuestCommand("sh", "-c", "mkdir -p -- \"$(dirname -- \"$1\")\" && exec cat > \"$1\"", "sh", guestPath) { User = "root", Scope = GuestScope.Root },
            content, null, cancellationToken);
    }

    /// <inheritdoc cref="WriteFileAsync(string, Stream, CancellationToken)"/>
    public Task WriteFileAsync(string guestPath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        => WriteFileAsync(guestPath, new MemoryStream(content.ToArray(), writable: false), cancellationToken);

    /// <summary>Reads a file of the guest.</summary>
    public async Task<byte[]> ReadFileAsync(string guestPath, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        var content = new MemoryStream();
        await RunFileCommandAsync($"read {guestPath}",
            new GuestCommand("cat", "--", guestPath) { User = "root", Scope = GuestScope.Root }, null, content, cancellationToken).ConfigureAwait(false);
        return content.ToArray();
    }

    private static void CheckPath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path.Contains('\0')) throw new ArgumentException("a path cannot hold NUL", nameof(path));
    }

    /// <summary>Runs a program with the given stdin and stdout; a non-zero exit fails with its stderr.</summary>
    private async Task RunFileCommandAsync(string operation, GuestCommand command, Stream? stdin, Stream? stdout, CancellationToken ct)
    {
        await using var p = await StartProcessAsync(command, ct).ConfigureAwait(false);
        using var kill = ct.Register(() => Kill(p));
        var input = Task.Run(() =>
        {
            try
            {
                if (stdin is not null)
                {
                    var buf = new byte[60000];
                    int n;
                    while ((n = stdin.Read(buf)) > 0) p.WriteStdin(buf.AsSpan(0, n));
                }
            }
            catch (IOException)
            {
                // The program stopped reading: its exit tells why.
            }
            finally
            {
                p.CloseStdin();
            }
        }, CancellationToken.None);
        var output = Task.Run(() =>
        {
            if (stdout is not null) p.Stdout.CopyTo(stdout);
            else p.Stdout.CopyTo(Stream.Null);
        }, CancellationToken.None);
        var error = Task.Run(() => new StreamReader(p.Stderr).ReadToEnd(), CancellationToken.None);
        GuestExitStatus status;
        try
        {
            status = await p.Exited.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (Exited && !ct.IsCancellationRequested)
        {
            throw Stopped();
        }
        await Task.WhenAll(input, output).ConfigureAwait(false);
        string stderr = (await error.ConfigureAwait(false)).Trim();
        if (status.ExitCode != 0 || status.Signal != 0)
            throw MapError(new GuestCommandException(operation, status.Signal != 0 ? 128 + status.Signal : status.ExitCode, stderr));
    }
}
