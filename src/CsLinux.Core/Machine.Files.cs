namespace CsLinux;

// Files of the guest, carried over the session service: archives by the guest's end's copy tool
// (go-linux's, which keeps extended attributes), single files by the base system's cat.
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
            Copy("in", guestDir), tarArchive, null, cancellationToken, ensureGuestEnd: true);
    }

    /// <summary>
    /// Writes a file of the guest, or a directory with everything in it, as a tar archive, as
    /// <c>docker cp</c> does from a container: the archive holds it under its own name.
    /// </summary>
    public Task CopyFromAsync(string guestPath, Stream tarArchive, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        return RunFileCommandAsync($"copy from {guestPath}",
            Copy("out", guestPath), null, tarArchive, cancellationToken, ensureGuestEnd: true);
    }

    private const string GuestCopy = "/usr/lib/cs-linux/copy";

    /// <summary>The guest's end's copy: <c>copy ROOT in DIR</c> or <c>copy ROOT out NAME</c>, in the image's root when there is one.</summary>
    private GuestCommand Copy(string way, string path)
        => new(GuestCopy, ImageRootPrefix, way, path) { User = "root", Dir = "/", Scope = GuestScope.System };

    private readonly SemaphoreSlim _guestEndStart = new(1, 1);

    /// <summary>Installs the guest's end once, for a machine that had no need of it at boot.</summary>
    private async Task EnsureGuestEndAsync(CancellationToken ct)
    {
        if (_guestEndInstalled) return;
        await _guestEndStart.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_guestEndInstalled) await InstallGuestEndAsync().ConfigureAwait(false);
        }
        finally
        {
            _guestEndStart.Release();
        }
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
    private async Task RunFileCommandAsync(string operation, GuestCommand command, Stream? stdin, Stream? stdout, CancellationToken ct, bool ensureGuestEnd = false)
    {
        if (ensureGuestEnd) await EnsureGuestEndAsync(ct).ConfigureAwait(false);
        await using var p = await StartProcessAsync(command, ct).ConfigureAwait(false);
        using var kill = ct.Register(() => Kill(p));
        // A source that fails to be read fails the operation with its error: the program is
        // killed, not given an end of its input, which could look whole (an archive that broke
        // between two entries).
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? sourceFailed = null;
        var input = Task.Run(() =>
        {
            try
            {
                if (stdin is not null)
                {
                    var buf = new byte[60000];
                    while (true)
                    {
                        int n;
                        try
                        {
                            n = stdin.Read(buf);
                        }
                        catch (Exception e)
                        {
                            sourceFailed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
                            Kill(p);
                            return;
                        }
                        if (n == 0) break;
                        p.WriteStdin(buf.AsSpan(0, n));
                    }
                }
                p.CloseStdin();
            }
            catch (IOException)
            {
                // The program stopped reading: its exit tells why.
                p.CloseStdin();
            }
        }, CancellationToken.None);
        // The program's output is read without holding threads while it runs. A destination that
        // fails to be written (a full disk, a broken network stream) must not wedge the transfer:
        // if the output simply stopped being read, the 256 KiB receive buffer would fill, the
        // receive loop would stall delivering the exit frame, and the wait on Exited below would
        // wait for the token alone and lose the real error. So on a write failure the program is
        // hung up at once and its output is drained to nowhere until it ends, so the exit frame
        // still arrives; the destination's error is the one reported. This mirrors go-linux's
        // Cmd.copy and Machine.Exec's over-budget handling.
        var dst = stdout ?? Stream.Null;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? outputFailed = null;
        var output = Task.Run(async () =>
        {
            var buf = new byte[81920];
            int n;
            while ((n = await p.Stdout.ReadAsync(buf).ConfigureAwait(false)) > 0)
            {
                if (outputFailed is not null) continue; // keep draining so the guest is not stuck
                try
                {
                    await dst.WriteAsync(buf.AsMemory(0, n)).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    outputFailed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
                    Kill(p);
                }
            }
        }, CancellationToken.None);
        var error = new StreamReader(p.Stderr).ReadToEndAsync();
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
        sourceFailed?.Throw();
        outputFailed?.Throw();
        string stderr = (await error.ConfigureAwait(false)).Trim();
        if (status.ExitCode != 0 || status.Signal != 0)
            throw MapError(new GuestCommandException(operation, status.Signal != 0 ? 128 + status.Signal : status.ExitCode, stderr));
    }
}
