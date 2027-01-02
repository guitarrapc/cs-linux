using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace CsLinux;

/// <summary>
/// Booted machines kept to start new ones from (<see cref="MachineConfig.BootTemplate"/>): a
/// snapshot of a machine of the same kind, taken once its base system is up and before anything of
/// the config's own (mounts, host programs) is put in. A machine made from one skips the kernel's
/// boot and the base system's start, which are most of the time to its first result. Templates are
/// kept in this process and in a directory (<see cref="MachineConfig.BootTemplateDirectory"/>), one
/// file per kind of machine, so the next process finds them too.
/// </summary>
internal static class BootTemplates
{
    /// <summary>Changes when what a template holds or how it is named changes, so older files are not read.</summary>
    internal const int Format = 4;
    /// <summary>The template files a directory keeps; the ones used longest ago go first.</summary>
    private const int MaxFiles = 8;
    /// <summary>Templates kept in this process.</summary>
    private const int MaxInProcess = 2;

    /// <summary>Whether machines map template files (Linux and macOS); tests turn it off to take Windows' way, which reads them.</summary>
    internal static bool MapFiles = true;

    private static readonly object s_lock = new();
    /// <summary>The templates of this process, the one used last first. A list of a class, not of tuples: an app under the JIT has its code precompiled.</summary>
    private static readonly List<Recent> s_recent = [];
    private sealed record Recent(string Key, MachineSnapshot Snapshot);
    /// <summary>The kinds this process failed to make a template of: they boot as before.</summary>
    private static readonly HashSet<string> s_failed = [];

    /// <summary>Set to write what the templates do on stderr (CSLINUX_TEMPLATE_TRACE=1).</summary>
    private static readonly bool s_trace = Environment.GetEnvironmentVariable("CSLINUX_TEMPLATE_TRACE") == "1";

    /// <summary>The directory templates are kept in when the config names none: <c>templates</c> in CSLINUX_CACHE, or in the user's cache directory.</summary>
    internal static string DefaultDirectory
        => Path.Combine(Environment.GetEnvironmentVariable("CSLINUX_CACHE") is { Length: > 0 } c
            ? c
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "cslinux"), "templates");

    /// <summary>
    /// The template to start a machine of this config from, made first if there is none; null when
    /// the config's machine boots (it cannot come from a template, or making one failed).
    /// </summary>
    public static MachineSnapshot? For(MachineConfig config)
    {
        if (KindOf(config) is not { } kind) return null;
        string path = kind.PathFor(config.Image), dir = kind.Directory;
        // The process's templates are those of a directory: one the config names afresh starts empty.
        string key = path;
        lock (s_lock)
        {
            for (int i = 0; i < s_recent.Count; i++)
            {
                var r = s_recent[i];
                if (r.Key != key) continue;
                s_recent.RemoveAt(i);
                s_recent.Insert(0, r);
                return r.Snapshot;
            }
            if (s_failed.Contains(key)) return null;
        }
        if (FromAhead(path) is { } ahead)
        {
            if (WriteFile(dir, path, ahead)) ahead = ReadFile(path) ?? ahead;
            Keep(key, ahead);
            return ahead;
        }
        var sw = Stopwatch.StartNew();
        var snapshot = ReadFile(path);
        if (snapshot is not null) Trace($"read {path} in {sw.Elapsed.TotalMilliseconds:F1} ms");
        if (snapshot is null)
        {
            try
            {
                // The machine boots on the thread pool: the caller's synchronization context (a UI
                // thread's) is not one the boot can wait on.
                snapshot = Task.Run(() => MakeAsync(config)).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                // A kind of machine that does not come up, or does not pause, boots each time as before.
                Trace($"no template: {e.Message}");
                lock (s_lock) s_failed.Add(key);
                return null;
            }
            Trace($"made a template in {sw.Elapsed.TotalMilliseconds:F1} ms ({snapshot.StoredBytes >> 10} KiB)");
            // Read back, the memory as the file's: the process then maps it as any later one does.
            if (WriteFile(dir, path, snapshot)) snapshot = ReadFile(path) ?? snapshot;
        }
        Keep(key, snapshot);
        return snapshot;
    }

    private static void Keep(string key, MachineSnapshot snapshot)
    {
        lock (s_lock)
        {
            s_recent.RemoveAll(r => r.Key == key);
            s_recent.Insert(0, new Recent(key, snapshot));
            while (s_recent.Count > MaxInProcess) s_recent.RemoveAt(s_recent.Count - 1);
        }
    }

    /// <summary>The templates machines that booted before their image was there are to become (<see cref="BootAhead"/>), by path.</summary>
    private static readonly Dictionary<string, (Task<MachineSnapshot> Made, long Number, Timer Expiry)> s_ahead = [];
    private static long s_expected;

    /// <summary>Says that <paramref name="made"/> will be the template at a path: a machine of the kind waits for it instead of making its own.</summary>
    internal static void Expect(string path, Task<MachineSnapshot> made)
    {
        // One no machine asks for within a while is let go, with its memory.
        lock (s_lock)
        {
            // The timer holds the number only, and ends with the entry: a snapshot that was taken is its taker's alone.
            Forget(path);
            var expiry = new Timer(static e => Expire(((string, long))e!), (path, ++s_expected), AheadKept, Timeout.InfiniteTimeSpan);
            s_ahead[path] = (made, s_expected, expiry);
        }
    }

    /// <summary>Whether a template booted ahead waits for a machine of the config; for tests.</summary>
    internal static bool Expects(MachineConfig config) => Awaited(config) is not null;

    /// <summary>What a machine of the config would wait for.</summary>
    internal static Task<MachineSnapshot>? Awaited(MachineConfig config)
    {
        string? path = KindOf(config)?.PathFor(config.Image);
        lock (s_lock) return path != null && s_ahead.TryGetValue(path, out var ahead) ? ahead.Made : null;
    }

    private static readonly TimeSpan AheadKept = TimeSpan.FromMinutes(1);

    private static void Expire((string Path, long Number) e)
    {
        lock (s_lock)
            if (s_ahead.TryGetValue(e.Path, out var now) && now.Number == e.Number) Forget(e.Path);
    }

    /// <summary>The caller holds the lock.</summary>
    private static void Forget(string path)
    {
        if (s_ahead.Remove(path, out var gone)) gone.Expiry.Dispose();
    }

    private static MachineSnapshot? FromAhead(string path)
    {
        Task<MachineSnapshot>? made;
        lock (s_lock)
        {
            if (!s_ahead.TryGetValue(path, out var ahead)) return null;
            made = ahead.Made;
        }
        var sw = Stopwatch.StartNew();
        try
        {
            var snapshot = made.GetAwaiter().GetResult();
            Trace($"waited {sw.Elapsed.TotalMilliseconds:F1} ms for a template booted ahead ({snapshot.StoredBytes >> 10} KiB)");
            return snapshot;
        }
        catch (Exception e)
        {
            // Made again, as if nothing had booted.
            Trace($"no template from the boot ahead: {e.Message}");
            return null;
        }
        finally
        {
            lock (s_lock)
                if (s_ahead.TryGetValue(path, out var now) && now.Made == made) Forget(path);
        }
    }

    /// <summary>A kind of machine but for its image: the directory of its template, and what the template's name says before the image.</summary>
    internal sealed record Kind(string Directory, string Name)
    {
        public string PathFor(MachineImage? image) => Path.Combine(Directory, KeyFor(image) + ".tmpl");

        public string KeyFor(MachineImage? image)
        {
            var id = MachineSnapshot.ImageIdentity.Of(image);
            return BootTemplates.Name(Encoding.UTF8.GetBytes($"{Name}image={(id is null ? "" : $"{id.Size}:{id.Head}")}\n"));
        }
    }

    internal static string? Key(MachineConfig c) => KindOf(c)?.KeyFor(c.Image);

    /// <summary>
    /// The kind of a config's machine, from everything the guest's boot depends on;
    /// null for a machine that boots each time: one whose devices or disks a snapshot cannot carry
    /// over, one with a console that would show the boot, and a deterministic one.
    /// </summary>
    internal static Kind? KindOf(MachineConfig c)
    {
        if (!c.BootTemplate || Environment.GetEnvironmentVariable("CSLINUX_TEMPLATE") == "0") return null;
        if (c.Deterministic || Environment.GetEnvironmentVariable("CSLINUX_DETERMINISTIC") == "1"
            || c.DeterministicRecord != null || c.DeterministicReplay != null || c.Hypervisor
            || c.Display != null || c.Sound || c.Shm || c.Wayland || c.Gpu || c.Gl || c.Va
            || c.Console != null || c.Disks.Count > 0 || c.Volumes.Count > 0
            || c.Network.Join != null || c.Network.Name != null) return null;
        var s = new StringBuilder();
        s.Append("format=").Append(Format).Append('\n');
        // The host's side of the guest's devices is this build's: another build may speak to them otherwise.
        s.Append("host=").Append(typeof(BootTemplates).Assembly.ManifestModule.ModuleVersionId).Append('\n');
        s.Append("kernel=").Append(MachineSnapshot.KernelDigestFor(c.Cpus)).Append('\n');
        s.Append("cpus=").Append(c.Cpus).Append('\n');
        s.Append("memory=").Append(c.MemoryBytes).Append('\n');
        s.Append("cmdline=").Append(c.Cmdline ?? "").Append('\n');
        s.Append("aslr=").Append(c.RandomizeAddresses).Append('\n');
        s.Append("initrd=").Append(c.Initrd is null ? "" : Convert.ToHexStringLower(SHA256.HashData(c.Initrd))).Append('\n');
        s.Append("reporting=").Append(c.FreePageReporting).Append('\n');
        s.Append("network=").Append(c.Network.Enabled).Append('\n');
        // An engine process's template came out of one: a machine without one does not start from it.
        if (c.Sandbox != MachineSandbox.None) s.Append("sandbox=").Append(c.Sandbox).Append('\n');
        return new Kind(c.BootTemplateDirectory ?? DefaultDirectory, s.ToString());
    }

    /// <summary>
    /// A template's file name from its key: FNV-1a's 128 bits in hex. Not SHA-256: a process's first
    /// SHA-256 loads OpenSSL, which costs a machine made from a template about a tenth of its time
    /// to the first result under the JIT. The keys are a process's own configs, not anyone else's.
    /// </summary>
    internal static string Name(ReadOnlySpan<byte> key)
    {
        UInt128 h = new(0x6c62272e07bb0142, 0x62b821756295c58d);
        UInt128 prime = new(0x0000000001000000, 0x000000000000013B);
        foreach (byte b in key)
        {
            h ^= b;
            h *= prime;
        }
        return h.ToString("x32");
    }

    private static Task<MachineSnapshot> MakeAsync(MachineConfig c) => BootAsync(MachineOf(c, c.Image), Task.CompletedTask);

    /// <summary>The config of the machine a template is made from: one of the config's kind, with nothing of its own.</summary>
    internal static MachineConfig MachineOf(MachineConfig c, MachineImage? image)
    {
        var config = new MachineConfig
        {
            Cpus = c.Cpus,
            MemoryBytes = c.MemoryBytes,
            Cmdline = c.Cmdline,
            RandomizeAddresses = c.RandomizeAddresses,
            Initrd = c.Initrd,
            Image = image,
            FreePageReporting = c.FreePageReporting,
            // The boot is short: interpreting it is faster than translating it.
            Jit = GuestJit.None,
            BootTemplate = false,
            Sandbox = c.Sandbox,
            // Whatever the machine it is for asked, and whatever CSLINUX_DIRECT says: the boot is the kernel's work.
            DirectExecution = false,
        };
        // A guest booted with a network keeps its device; this one reaches nothing.
        if (c.Network.Enabled) config.Network.Permit = static (_, _) => ValueTask.FromResult(false);
        return config;
    }

    /// <summary>Boots a template's machine, and saves it once its base system is up and its image, if it waits for one, is in place.</summary>
    internal static async Task<MachineSnapshot> BootAsync(MachineConfig config, Task image)
    {
        using var machine = new Machine(config);
        var run = machine.RunAsync();
        await image.ConfigureAwait(false);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            return await machine.SnapshotAsync(limit.Token).ConfigureAwait(false);
        }
        catch (SnapshotBlockedException)
        {
            // A task of the base system was busy at the first try (its start's last steps).
            await Task.Delay(50, limit.Token).ConfigureAwait(false);
            return await machine.SnapshotAsync(limit.Token).ConfigureAwait(false);
        }
        finally
        {
            if (run.IsFaulted) _ = run.Exception;
        }
    }

    private static MachineSnapshot? ReadFile(string path)
    {
        try
        {
            // Kept open by the snapshot (StoredMemory.File) when it is read; closed here otherwise.
            var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16);
            MachineSnapshot s;
            try
            {
                s = Read(f, path);
            }
            catch
            {
                f.Dispose();
                throw;
            }
            // The file's time says which templates were used last (MaxFiles).
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return s;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A file cut short (a full disk) or of another build: made again.
            Trace($"cannot read {path}: {e.Message}");
            try { File.Delete(path); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            return null;
        }
    }

    /// <summary>Writes a template where other processes find it (in its place at once, or not at all), then removes the oldest beyond <see cref="MaxFiles"/>.</summary>
    private static bool WriteFile(string dir, string path, MachineSnapshot snapshot)
    {
        string part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            Directory.CreateDirectory(dir);
            using (var f = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                Write(f, snapshot);
            File.Move(part, path, overwrite: true);
            var files = new DirectoryInfo(dir).GetFiles("*.tmpl").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var old in files.Skip(MaxFiles)) old.Delete();
            // A process that stopped while writing leaves its part behind.
            foreach (var stale in new DirectoryInfo(dir).GetFiles("*.part").Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddMinutes(-10))) stale.Delete();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A read-only or full cache: the template serves this process only.
            Trace($"cannot write {path}: {e.Message}");
            try { File.Delete(part); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    private const string Magic = "cs-linux template\n";

    /// <summary>
    /// Writes a template: <see cref="MachineSnapshot.WriteTo"/>'s content with a binary header, which
    /// reads in microseconds where the JSON one costs a process that has not used System.Text.Json
    /// yet some 20 ms under the JIT.
    /// </summary>
    internal static void Write(Stream output, MachineSnapshot s)
    {
        using var w = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        w.Write(Encoding.ASCII.GetBytes(Magic));
        w.Write(Format);
        w.Write(s.Kernel);
        w.Write(s.Cpus);
        w.Write(s.MemoryBytes);
        w.Write(s.MonotonicNs);
        w.Write(s.Vsock.Ready);
        w.Write(s.Vsock.GuestCid);
        w.Write(s.Vsock.MaxPacket);
        w.Write(s.Vsock.NextPort);
        w.Write(s.Network);
        w.Write(s.Image is not null);
        if (s.Image is { } image)
        {
            w.Write(image.Size);
            w.Write(image.Head);
        }
        w.Write(s.GuestEnd);
        w.Write(s.Balloon is not null);
        if (s.Balloon is { } b)
        {
            w.Write(b.Transport.Device);
            w.Write(b.Transport.Status);
            w.Write(b.Transport.Features);
            w.Write(b.Actual);
            w.Write(b.Transport.Queues.Length);
            foreach (var q in b.Transport.Queues)
            {
                w.Write(q.Index);
                w.Write(q.Num);
                w.Write(q.Desc);
                w.Write(q.Avail);
                w.Write(q.Used);
                w.Write(q.LastAvail);
            }
        }
        // A template is taken before anything of a config's own is put in: no mounts, no programs.
        // Its memory is stored in chunks of whole 64 KiB pages (the runs, joined where they share
        // one), one after the other from an aligned offset: a machine maps each in place.
        var chunks = Chunks(s.Pages);
        w.Write(chunks.Count);
        foreach (var (offset, length) in chunks)
        {
            w.Write(offset);
            w.Write(length);
        }
        w.Flush();
        WriteChunks(output, (output.Position + (long)Align - 1) / (long)Align * (long)Align, s.Pages, chunks);
    }

    /// <summary>The chunks of whole 64 KiB pages that hold <paramref name="pages"/>: the runs, joined where they share one.</summary>
    internal static List<(ulong Offset, ulong Length)> Chunks(IReadOnlyList<MachineSnapshot.PageRun> pages)
    {
        var chunks = new List<(ulong Offset, ulong Length)>();
        foreach (var run in pages)
        {
            ulong start = run.Offset / Align * Align, end = (run.Offset + (ulong)run.Data.Length + Align - 1) / Align * Align;
            if (chunks.Count > 0 && start <= chunks[^1].Offset + chunks[^1].Length)
                chunks[^1] = (chunks[^1].Offset, end - chunks[^1].Offset);
            else
                chunks.Add((start, end - start));
        }
        return chunks;
    }

    /// <summary>Writes the chunks' memory one after the other from <paramref name="at"/> (aligned): the pages' bytes, zeros elsewhere.</summary>
    internal static void WriteChunks(Stream output, long at, IReadOnlyList<MachineSnapshot.PageRun> pages, List<(ulong Offset, ulong Length)> chunks)
    {
        int next = 0;
        foreach (var (offset, length) in chunks)
        {
            var data = new byte[length];
            for (; next < pages.Count && pages[next].Offset < offset + length; next++)
                pages[next].Data.CopyTo(data, (long)(pages[next].Offset - offset));
            output.Position = at;
            output.Write(data);
            at += (long)length;
        }
    }

    /// <summary>The alignment of a template's memory, in the guest and in its file: a host page (4, 16 or 64 KiB) divides it.</summary>
    private const ulong Align = 65536;

    /// <summary>Reads what <see cref="Write"/> wrote, and checks that this kernel build can resume it.</summary>
    internal static MachineSnapshot Read(FileStream input, string path)
    {
        try
        {
            return ReadChecked(input, path);
        }
        catch (FormatException e)
        {
            // A string's length that is none.
            throw new InvalidDataException("the template's header is corrupt", e);
        }
    }

    private static MachineSnapshot ReadChecked(FileStream input, string path)
    {
        using var r = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        if (Encoding.ASCII.GetString(r.ReadBytes(Magic.Length)) != Magic) throw new InvalidDataException("not a cs-linux template");
        if (r.ReadInt32() != Format) throw new InvalidDataException("a template of another format");
        string kernel = r.ReadString();
        int cpus = r.ReadInt32();
        ulong memory = r.ReadUInt64(), monotonic = r.ReadUInt64();
        var vsock = new MachineSnapshot.VsockState(r.ReadBoolean(), r.ReadUInt64(), r.ReadInt32(), r.ReadUInt32());
        bool network = r.ReadBoolean();
        var image = r.ReadBoolean() ? new MachineSnapshot.ImageIdentity(r.ReadInt64(), r.ReadString()) : null;
        bool guestEnd = r.ReadBoolean();
        MachineSnapshot.BalloonState? balloon = null;
        if (r.ReadBoolean())
        {
            int device = r.ReadInt32(), status = r.ReadInt32();
            ulong features = r.ReadUInt64();
            uint actual = r.ReadUInt32();
            int n = r.ReadInt32();
            if (n is < 0 or > 64) throw new InvalidDataException("the template's balloon is corrupt");
            var queues = new Virtio.VirtqState[n];
            for (int i = 0; i < n; i++) queues[i] = new Virtio.VirtqState(r.ReadInt32(), r.ReadInt32(), r.ReadUInt64(), r.ReadUInt64(), r.ReadUInt64(), r.ReadUInt16());
            balloon = new MachineSnapshot.BalloonState(new Virtio.VirtioDeviceState(device, status, features, queues), actual);
        }
        int count = r.ReadInt32();
        if (count < 0 || count > 1 << 16) throw new InvalidDataException("the template's memory chunks are corrupt");
        var chunks = new (ulong Offset, ulong Length)[count];
        ulong stored = 0;
        for (int i = 0; i < count; i++)
        {
            chunks[i] = (r.ReadUInt64(), r.ReadUInt64());
            if (chunks[i].Offset % Align != 0 || chunks[i].Length % Align != 0) throw new InvalidDataException("the template's memory chunks are corrupt");
            stored += chunks[i].Length;
        }
        long dataStart = (input.Position + (long)Align - 1) / (long)Align * (long)Align;
        // Mapped: a file shorter than its chunks would fault where the guest reads.
        if (stored > memory || stored > long.MaxValue || input.Length - dataStart < (long)stored) throw new InvalidDataException("the template is cut short");
        var s = new MachineSnapshot(kernel, memory, [], monotonic, vsock, network, image, [], [], guestEnd, cpus, balloon)
        {
            Stored = new MachineSnapshot.StoredMemory(path, input, dataStart, chunks),
        };
        s.Validate();
        return s;
    }

    private static void Trace(string message)
    {
        if (s_trace) Console.Error.WriteLine("cslinux: template: " + message);
    }
}
