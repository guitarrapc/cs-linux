using System.Collections.Concurrent;

namespace CsLinux;

// A guest-side file-system service: a long-lived guest process running the host-program stub
// (hostprog), whose system calls the Machine drives over the session, as go-linux's Machine.FS
// does. The file operations whose exact meaning a BusyBox command cannot give — rename(2) for
// MoveAsync, symlinkat(2) and linkat(2) for the link methods — go through it, so a move to the
// same path keeps the file, a failed move does not delete its destination, and a link at a name
// that is a directory is refused (EEXIST) instead of being made inside it.
public sealed partial class Machine
{
    // The file-system service runs the host-program stub as a dedicated program of its own, not
    // one of the configured HostPrograms, so it is served without a MaxHostPrograms slot.
    private readonly ConcurrentDictionary<string, HostProgram> _dynamicPrograms = new(StringComparer.Ordinal);
    private volatile HostProgramProcess? _fs;
    private GuestProcess? _fsProcess;
    private TaskCompletionSource? _fsClose;
    private readonly SemaphoreSlim _fsStart = new(1, 1);
    private const string FsServicePath = "/.cs-linux-fs";

    /// <summary>The guest file-system service, started once: its process runs in the image's root when there is one.</summary>
    private async Task<HostProgramProcess> FileSystemAsync(CancellationToken ct)
    {
        if (_fs is { } ready) return ready;
        await _fsStart.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_fs is { } already) return already;
            await EnsureGuestEndAsync(ct).ConfigureAwait(false);
            EnsureProgramListener();

            var captured = new TaskCompletionSource<HostProgramProcess>(TaskCreationOptions.RunContinuationsAsynchronously);
            var close = new TaskCompletionSource();
            _fsClose = close;
            // The stub connects back and is served as a host program whose delegate hands its
            // process to us and then keeps it alive until the machine closes (its token cancels at
            // shutdown) or FinishFileSystem releases it.
            _dynamicPrograms[System.Text.Encoding.UTF8.GetString(Wire.ProgramFile(FsServicePath))] = new HostProgram(FsServicePath, async (proc, token) =>
            {
                captured.TrySetResult(proc);
                using (token.Register(() => close.TrySetResult()))
                    await close.Task.ConfigureAwait(false);
                return 0;
            });

            await RunFileCommandAsync("install the file-system service",
                new GuestCommand("sh", "-c", InstallProgramFile, "sh", ImageRootPrefix + FsServicePath) { User = "root", Dir = "/", Scope = GuestScope.System },
                new MemoryStream(Wire.ProgramFile(FsServicePath), writable: false), null, ct).ConfigureAwait(false);
            var process = await StartProcessAsync(new GuestCommand(FsServicePath) { User = "root", Scope = GuestScope.Root }, ct).ConfigureAwait(false);
            _fsProcess = process;
            // If the stub ends before it connects (it could not run), fail rather than wait.
            _ = process.Exited.ContinueWith(_ => captured.TrySetException(
                new IOException("the guest file-system service ended before it started")), TaskScheduler.Default);

            var fs = await captured.Task.WaitAsync(ct).ConfigureAwait(false);
            _fs = fs;
            return fs;
        }
        finally
        {
            _fsStart.Release();
        }
    }
}
