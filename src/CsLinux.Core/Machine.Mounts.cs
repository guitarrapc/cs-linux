namespace CsLinux;

// Host directories in the guest: a 9P2000.L server on vsock port 564, and the guest's mount
// helper run as root after boot. A port of go-linux's mount.go (MIT, Copyright (c) goccy).
public sealed partial class Machine
{
    /// <summary>Whom the guest's files on the host directories belong to.</summary>
    internal P9Owners HostFileOwners { get; } = new();

    /// <summary>The guest's tool box: <c>kwbox 9p NAME PATH [ro]</c> connects to the host's file server and mounts the export NAME.</summary>
    private const string MountHelper = "/usr/bin/kwbox";

    private readonly object _prepareLock = new();
    private Task? _prepare;
    /// <summary>Set while the machine's own preparation runs programs: they must not wait for it.</summary>
    private readonly AsyncLocal<bool> _preparing = new();
    private (Mount Mount, HostDirFs Fs)[] _mounts = [];
    private IDisposable? _p9Listener;
    private ShareWatch[] _shareWatches = [];

    private const string RepeatProgram = "/usr/lib/cs-linux/repeat";

    /// <summary>Checks the configured mounts before anything boots.</summary>
    private void ResolveMounts()
    {
        var resolved = new List<(Mount, HostDirFs)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in _config.Mounts)
        {
            ArgumentNullException.ThrowIfNull(m);
            if (!seen.Add(m.GuestPath)) throw new ArgumentException($"mount path {m.GuestPath}: mounted twice");
            resolved.Add((m, new HostDirFs(m.HostPath)));
        }
        _mounts = [.. resolved.OrderBy(r => Depth(r.Item1.GuestPath))];
    }

    /// <summary>
    /// How deep a cleaned guest path is. Mounts are made in this order, whatever order they are written in: a
    /// path comes after every path it is inside of, whose mount would else hide it. Paths as deep as each
    /// other keep their order.
    /// </summary>
    private static int Depth(string guestPath) => guestPath.Count(c => c == '/');

    /// <summary>Whether a cleaned guest path is inside of another (and is not that path itself).</summary>
    private static bool IsInside(string path, string outer)
        => path.Length > outer.Length && path[outer.Length] == '/' && path.StartsWith(outer, StringComparison.Ordinal);

    /// <summary>
    /// Waits for the machine's preparation after boot (the mounts, then the host programs), started
    /// when the machine starts running. A failure fails every program after it too.
    /// </summary>
    private Task PrepareAsync(CancellationToken ct)
    {
        if (_preparing.Value) return Task.CompletedTask;
        Task prepare;
        lock (_prepareLock)
        {
            prepare = _prepare ??= _mounts.Length == 0 && _volumes.Length == 0 && _programs.Count == 0 && !HasImageRoot && _config.Network.Name is null && _restoredFrom is null ? Task.CompletedTask : Task.Run(PrepareAllAsync, CancellationToken.None);
        }
        return prepare.IsCompleted ? prepare : prepare.WaitAsync(ct);
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private async Task PrepareAllAsync()
    {
        _preparing.Value = true;
        // The guest's end inflates while the guest boots.
        bool image = HasImageRoot;
        if (image || _programs.Count > 0) _ = GuestEndExecutable();
        // The order: the guest's end, which an image's root needs; the root; and in it the volumes, the mounts
        // and the programs' files.
        if (_restoredFrom is { } saved)
        {
            // A restored guest has its root, and the guest's end if the saved machine had it, as they were saved.
            _guestEndInstalled = saved.GuestEnd;
            await UndoSavedAsync(saved).ConfigureAwait(false);
            if (!saved.GuestEnd && _programs.Count > 0) await InstallGuestEndAsync().ConfigureAwait(false);
        }
        else
        {
            // A machine on a network is called by its name there.
            if (_config.Network.Name is { } name)
                await RunFileCommandAsync("the machine's name", new GuestCommand("hostname", name) { User = "root", Dir = "/", Scope = GuestScope.System }, null, null, _done.Token).ConfigureAwait(false);
            if (image || _programs.Count > 0) await InstallGuestEndAsync().ConfigureAwait(false);
            if (_config.Image is PendingImage pending) await pending.Ready.WaitAsync(_done.Token).ConfigureAwait(false);
            if (image) await EnterImageAsync().ConfigureAwait(false);
        }
        if (_mounts.Length > 0 || _volumes.Length > 0) await MountAllAsync(_restoredFrom).ConfigureAwait(false);
        await InstallProgramsAsync().ConfigureAwait(false);
    }

    /// <summary>Mounts the volumes and the host directories, the outer ones first.</summary>
    /// <param name="saved">The snapshot the machine was restored from: it has its volumes mounted as they were saved.</param>
    private async Task MountAllAsync(MachineSnapshot? saved)
    {
        bool IsNested(string path) => _mounts.Any(m => IsInside(path, m.Mount.GuestPath)) || _volumes.Any(v => IsInside(path, v.Volume.GuestPath));
        var places = new List<(string GuestPath, Func<Task> Mount)>();
        if (saved is null)
        {
            // What an empty volume takes is the root's, not what is mounted over it: all are filled before anything
            // is mounted that could hide the root's files, or the place where they are filled.
            var nested = Enumerable.Range(0, _volumes.Length).ToLookup(i => IsNested(_volumes[i].Volume.GuestPath));
            foreach (int i in nested[true])
            {
                if (!_volumes[i].Volume.ReadOnly) await RunVolumeScriptAsync(i, "fill").ConfigureAwait(false);
                places.Add((_volumes[i].Volume.GuestPath, () => RunVolumeScriptAsync(i, "mount")));
            }
            foreach (int i in nested[false]) await RunVolumeScriptAsync(i, "fill-and-mount").ConfigureAwait(false);
        }
        else
        {
            // A saved volume inside of a host directory went with the saved directory's mount, or the config's hides it:
            // it is mounted again, as it is. Filling it is a new volume's.
            string[] directories = [.. saved.Mounts, .. _mounts.Select(m => m.Mount.GuestPath)];
            for (int n = 0; n < _volumes.Length; n++)
            {
                int i = n;
                string path = _volumes[i].Volume.GuestPath;
                if (directories.Any(d => IsInside(path, d))) places.Add((path, () => RunVolumeScriptAsync(i, "mount")));
            }
        }
        if (_mounts.Length > 0)
        {
            var mountShare = ServeShares();
            foreach (var (m, fs) in _mounts) places.Add((m.GuestPath, () => mountShare(m, fs)));
        }
        foreach (var place in places.OrderBy(p => Depth(p.GuestPath))) await place.Mount().ConfigureAwait(false);
    }

    /// <summary>Starts the host directories' file server; what it returns mounts one of them.</summary>
    private Func<Mount, HostDirFs, Task> ServeShares()
    {
        var server = new P9Server(HostFileOwners);
        _p9Listener = ListenVsock(P9Server.Port, conn =>
        {
            // Each mount is one connection, answered on its own thread until it ends.
            var thread = new Thread(() => server.Serve(conn, conn.Reset)) { IsBackground = true, Name = "9p server" };
            thread.Start();
        });
        var edits = new HostEdits(StartRepeatAsync, _done.Token);
        var watches = new List<ShareWatch>();
        return (m, fs) =>
        {
            var export = server.Add(fs, m.ReadOnly);
            string at = ImageRootPrefix + m.GuestPath;
            if (edits.Add(fs, at) is { } watch)
            {
                (export.Watch, export.Edits) = (watch, edits);
                watches.Add(watch);
                _shareWatches = [.. watches];
                if (_done.IsCancellationRequested) watch.Dispose();
            }
            // A read-only mount is read-only as a mount, not as a file system, so that the host's changes can be
            // repeated on it. The server refuses every write to it whatever the guest does.
            var command = m.ReadOnly
                ? new GuestCommand("sh", "-c", "\"$0\" 9p \"$1\" \"$2\" && mount -o remount,bind,ro \"$1\" \"$2\"", MountHelper, export.Name, at) { User = "root", Dir = "/", Scope = GuestScope.System }
                : new GuestCommand(MountHelper, "9p", export.Name, at) { User = "root", Dir = "/", Scope = GuestScope.System };
            return RunFileCommandAsync($"mount {m.HostPath} at {m.GuestPath}", command, null, null, _done.Token);
        };
    }

    /// <summary>Starts the guest's program that repeats the host's changes (<see cref="HostEdits"/>).</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder<>))]
    private async Task<GuestProcess> StartRepeatAsync(CancellationToken ct)
    {
        await RunFileCommandAsync("install the program that repeats the host's changes",
            new GuestCommand("sh", "-c", InstallProgramFile, "sh", RepeatProgram) { User = "root", Dir = "/", Scope = GuestScope.System },
            new MemoryStream(HostEdits.Executable(), writable: false), null, ct).ConfigureAwait(false);
        return await StartProcessAsync(new GuestCommand(RepeatProgram) { User = "root", Dir = "/", Scope = GuestScope.System }, ct).ConfigureAwait(false);
    }
}
