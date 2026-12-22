namespace CsLinux;

// Host programs: the guest's end of them (go-linux's internal/hostprog/guest, registered with
// binfmt_misc), the programs' files, and the host's vsock port their processes connect to. A port
// of go-linux's program.go (MIT, Copyright (c) Masaaki Goshima).
public sealed partial class Machine
{
    /// <summary>How many processes may run a host program at once when <see cref="MachineConfig.MaxHostPrograms"/> is 0.</summary>
    public const int DefaultMaxHostPrograms = 32;

    private const string GuestEnd = "/usr/lib/cs-linux/hostprog";
    private const string GuestEndRule = "cs-linux";

    // $1 is the end's path, $2 the rule's name and $3 the rule; the executable comes on stdin. The
    // rule goes to the kernel in one write, which is what it takes for one rule. Its other names
    // (enter, forward, init, copy, killall) are go-linux's tools under the same executable; first
    // and becomefirst are cs-linux's (scripts/hostprog/).
    private const string InstallGuestEnd = """
        set -e
        d=/proc/sys/fs/binfmt_misc
        mountpoint -q $d || mount -t binfmt_misc binfmt_misc $d
        [ ! -e "$d/$2" ] || echo -1 > "$d/$2"
        mkdir -p "$(dirname "$1")"
        rm -f "$1"
        cat > "$1"
        chmod 755 "$1"
        for name in enter first becomefirst forward init copy killall; do ln -sf "$(basename "$1")" "$(dirname "$1")/$name"; done
        printf '%s' "$3" > $d/register
        """;

    private const string InstallProgramFile = "mkdir -p \"$(dirname \"$1\")\" && rm -f \"$1\" && cat > \"$1\" && chmod 755 \"$1\"";

    private Dictionary<string, HostProgram> _programs = new(StringComparer.Ordinal);
    private SemaphoreSlim? _programSlots;
    private IDisposable? _programListener;
    private readonly object _programListenerLock = new();

    /// <summary>Starts the host-program vsock listener once; both configured programs and the file-system service use it.</summary>
    private void EnsureProgramListener()
    {
        if (_programListener is not null) return;
        lock (_programListenerLock)
            _programListener ??= ListenVsock(Wire.Port, conn => _ = Task.Run(() => RunProgramAsync(conn)));
    }

    /// <summary>Checks the configured programs before anything boots.</summary>
    private void ResolvePrograms()
    {
        var set = new Dictionary<string, HostProgram>(StringComparer.Ordinal);
        foreach (var p in _config.Programs)
        {
            ArgumentNullException.ThrowIfNull(p);
            if (!set.TryAdd(System.Text.Encoding.UTF8.GetString(Wire.ProgramFile(p.Path)), p))
                throw new ArgumentException($"program path {p.Path}: given twice");
        }
        if (_config.MaxHostPrograms < 0) throw new ArgumentException("MaxHostPrograms cannot be negative");
        _programs = set;
    }

    /// <summary>The binfmt_misc rule: files that start with the mark run through the guest's end, keeping the name they were called by (P) and the end held open (F).</summary>
    private static string GuestEndRegistration()
    {
        var mark = new System.Text.StringBuilder();
        foreach (char c in Wire.Magic) mark.Append($"\\x{(int)c:x2}");
        return $":{GuestEndRule}:M::{mark}::{GuestEnd}:PF";
    }

    /// <summary>Installs the guest's end of host programs, which also enters an image's root.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private async Task InstallGuestEndAsync()
    {
        await RunFileCommandAsync("install the guest's end of host programs",
            new GuestCommand("sh", "-c", InstallGuestEnd, "sh", GuestEnd, GuestEndRule, GuestEndRegistration()) { User = "root", Dir = "/", Scope = GuestScope.System },
            new MemoryStream(await GuestEndExecutable().ConfigureAwait(false), writable: false), null, _done.Token).ConfigureAwait(false);
        _guestEndInstalled = true;
    }

    /// <summary>
    /// The guest's end of host programs: go-linux's internal/hostprog/guest (MIT, Copyright (c)
    /// Masaaki Goshima), an arm64 Linux executable embedded deflated from Resources/hostprog.linux-arm64.
    /// Inflated once per process, on the thread pool: <see cref="PrepareAllAsync"/> starts it before
    /// it waits for the guest to boot, so it is ready by the time the guest asks for it.
    /// </summary>
    internal static Task<byte[]> GuestEndExecutable() => s_guestEnd.Value;
    private static readonly Lazy<Task<byte[]>> s_guestEnd = new(static () => Task.Run(static () => Assets.Read("hostprog")));

    /// <summary>Whether the guest has the guest's end (installed here, or in the machine a snapshot saved).</summary>
    private volatile bool _guestEndInstalled;

    /// <summary>Installs the programs' files, and serves their processes.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private async Task InstallProgramsAsync()
    {
        if (_programs.Count == 0) return;
        int limit = _config.MaxHostPrograms > 0 ? _config.MaxHostPrograms : DefaultMaxHostPrograms;
        _programSlots = new SemaphoreSlim(limit, limit);
        EnsureProgramListener();
        foreach (var p in _programs.Values)
        {
            await RunFileCommandAsync($"program {p.Path}",
                new GuestCommand("sh", "-c", InstallProgramFile, "sh", ImageRootPrefix + p.Path) { User = "root", Dir = "/", Scope = GuestScope.System },
                new MemoryStream(Wire.ProgramFile(p.Path), writable: false), null, _done.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Serves a dynamic program (the file-system service): no MaxHostPrograms slot, its own lifetime.</summary>
    private async Task ServeDynamicAsync(HostProgramSession s, HostProgram program)
    {
        s.Serve();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(s.Done, _done.Token);
        int code;
        try
        {
            code = await program.Run(new HostProgramProcess(s), cts.Token).ConfigureAwait(false);
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            code = (int)Wire.CannotRun;
        }
        catch (Exception e)
        {
            await s.ExitAsync(Wire.CannotRun, $"cs-linux: {program.Path}: {e.GetType().Name}: {e.Message}\n").ConfigureAwait(false);
            return;
        }
        await s.ExitAsync((uint)code, "").ConfigureAwait(false);
    }

    /// <summary>Serves one guest process that executed a program's file.</summary>
    private async Task RunProgramAsync(VsockConnection conn)
    {
        HostProgramSession s;
        try
        {
            s = HostProgramSession.Accept(conn);
        }
        catch (Exception)
        {
            conn.Reset();
            return;
        }
        if (!_programs.TryGetValue(s.File, out var program))
        {
            // The file-system service (and any other dynamic program) is served without a slot.
            if (_dynamicPrograms.TryGetValue(s.File, out var dynamic))
            {
                await ServeDynamicAsync(s, dynamic).ConfigureAwait(false);
                return;
            }
            await s.ExitAsync(Wire.CannotRun, "cs-linux: the file is not a program of this machine's host\n").ConfigureAwait(false);
            return;
        }
        var slots = _programSlots!;
        if (!slots.Wait(0))
        {
            await s.ExitAsync(Wire.CannotRun, $"cs-linux: {program.Path}: the machine runs as many host programs as MaxHostPrograms allows\n").ConfigureAwait(false);
            return;
        }
        try
        {
            s.Serve();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(s.Done, _done.Token);
            int code;
            try
            {
                code = await program.Run(new HostProgramProcess(s), cts.Token).ConfigureAwait(false);
            }
            catch (Exception) when (cts.IsCancellationRequested)
            {
                // The process is gone: nobody sees its status.
                code = (int)Wire.CannotRun;
            }
            catch (Exception e)
            {
                await s.ExitAsync(Wire.CannotRun, $"cs-linux: {program.Path}: {e.GetType().Name}: {e.Message}\n").ConfigureAwait(false);
                return;
            }
            await s.ExitAsync((uint)code, "").ConfigureAwait(false);
        }
        finally
        {
            slots.Release();
        }
    }
}
