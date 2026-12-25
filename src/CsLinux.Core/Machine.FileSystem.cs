using System.Globalization;
using System.Text;

namespace CsLinux;

/// <summary>What kind of file a guest path names.</summary>
public enum GuestFileKind { File, Directory, SymbolicLink, CharacterDevice, BlockDevice, Fifo, Socket, Other }

/// <summary>A file of the guest as <c>stat</c> describes it.</summary>
/// <param name="Path">The guest path it was asked by (for a directory entry, the directory's path and its name).</param>
/// <param name="Kind">File, directory, symbolic link and so on.</param>
/// <param name="Mode">Permission bits, with setuid, setgid and sticky.</param>
/// <param name="Size">Bytes (of a symbolic link: of its target's path).</param>
/// <param name="ModifiedTime">The last change of its content.</param>
/// <param name="AccessTime">The last read.</param>
/// <param name="Uid">Owner.</param>
/// <param name="Gid">Group.</param>
/// <param name="Links">Hard links.</param>
public sealed record GuestFileInfo(string Path, GuestFileKind Kind, UnixFileMode Mode, long Size,
    DateTimeOffset ModifiedTime, DateTimeOffset AccessTime, int Uid, int Gid, int Links)
{
    /// <summary>The last element of <see cref="Path"/>.</summary>
    public string Name => Path.TrimEnd('/') is { Length: > 0 } p ? p[(p.LastIndexOf('/') + 1)..] : "/";
    public bool IsDirectory => Kind == GuestFileKind.Directory;
}

// The guest's file system as its programs see it, worked on in place by programs of the base
// system (busybox stat, find, mkdir, rm, mv, ln, chmod, chown, touch), as root, over the
// session service. Paths go to the programs as arguments, never through a shell's parsing.
// Errors of the guest come back as .NET's (for every file operation, ReadFileAsync and the
// copies included): FileNotFoundException, DirectoryNotFoundException, an IOException around an
// UnauthorizedAccessException, or GuestCommandException with the guest's message.
public sealed partial class Machine
{
    // Mode (hex), size, atime, mtime, uid, gid, links, then mtime and atime again with their fractions.
    private const string StatFormat = "%f %s %X %Y %u %g %h %y %x";

    /// <summary>Describes a guest file; with <paramref name="followLinks"/> false a symbolic link is described as itself.</summary>
    public async Task<GuestFileInfo> StatAsync(string guestPath, bool followLinks = true, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        string[] args = followLinks ? ["stat", "-L", "-c", StatFormat, "--", guestPath] : ["stat", "-c", StatFormat, "--", guestPath];
        string line = await FsTextAsync($"stat {guestPath}", new GuestCommand(args[0], args[1..]) { User = "root", Scope = GuestScope.Root }, cancellationToken).ConfigureAwait(false);
        return ParseStat(guestPath, line.TrimEnd('\n'));
    }

    /// <summary>Whether a guest path names anything (a dangling symbolic link counts).</summary>
    public async Task<bool> ExistsAsync(string guestPath, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        var r = await ExecAsync(new GuestCommand("sh", "-c", "[ -e \"$1\" ] || [ -L \"$1\" ]", "sh", guestPath) { User = "root", Scope = GuestScope.Root }, cancellationToken).ConfigureAwait(false);
        return r.ExitCode == 0;
    }

    /// <summary>Lists a guest directory, sorted by name; symbolic links are described as themselves.</summary>
    public async Task<IReadOnlyList<GuestFileInfo>> ReadDirectoryAsync(string guestPath, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        // Per entry: its stat line, then its path ending in NUL (a name may hold a newline).
        var cmd = new GuestCommand("sh", "-c",
            "[ -d \"$1\" ] || { if [ -e \"$1\" ]; then echo \"$1: Not a directory\"; else echo \"$1: No such file or directory\"; fi >&2; exit 1; }; " +
            "exec find \"$1\"/ -mindepth 1 -maxdepth 1 -exec stat -c \"$2\" {} \\; -print0", "sh", guestPath, StatFormat) { User = "root", Scope = GuestScope.Root };
        string text = await FsTextAsync($"list {guestPath}", cmd, cancellationToken).ConfigureAwait(false);
        var list = new List<GuestFileInfo>();
        string dir = guestPath.TrimEnd('/');
        for (int i = 0; i < text.Length;)
        {
            int nl = text.IndexOf('\n', i);
            int nul = nl < 0 ? -1 : text.IndexOf('\0', nl + 1);
            if (nul < 0) break;
            string name = text[(nl + 1)..nul];
            name = name[(name.LastIndexOf('/') + 1)..];
            list.Add(ParseStat(dir + "/" + name, text[i..nl]));
            i = nul + 1;
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return list;
    }

    /// <summary>Where a guest symbolic link points, as stored.</summary>
    public async Task<string> ReadLinkAsync(string guestPath, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        var cmd = new GuestCommand("sh", "-c",
            "[ -L \"$1\" ] || { if [ -e \"$1\" ]; then echo \"$1: Not a symbolic link\"; else echo \"$1: No such file or directory\"; fi >&2; exit 1; }; exec readlink -- \"$1\"", "sh", guestPath) { User = "root", Scope = GuestScope.Root };
        string s = await FsTextAsync($"readlink {guestPath}", cmd, cancellationToken).ConfigureAwait(false);
        return s.EndsWith('\n') ? s[..^1] : s;
    }

    /// <summary>Makes a guest directory; with <paramref name="parents"/>, also the missing ones above it, and no error if it exists.</summary>
    public Task CreateDirectoryAsync(string guestPath, UnixFileMode? mode = null, bool parents = false, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        var args = new List<string> { "mkdir" };
        if (parents) args.Add("-p");
        if (mode is { } m) args.AddRange(["-m", Octal(m)]);
        args.AddRange(["--", guestPath]);
        return FsAsync($"mkdir {guestPath}", new GuestCommand("mkdir", args.Skip(1)) { User = "root", Scope = GuestScope.Root }, cancellationToken);
    }

    /// <summary>
    /// Removes a guest file, symbolic link or empty directory; with <paramref name="recursive"/>, a
    /// directory with everything in it, and no error if nothing is there.
    /// </summary>
    public Task DeleteAsync(string guestPath, bool recursive = false, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        var cmd = recursive
            ? new GuestCommand("rm", "-rf", "--", guestPath) { User = "root", Scope = GuestScope.Root }
            : new GuestCommand("sh", "-c", "if [ -d \"$1\" ] && [ ! -L \"$1\" ]; then exec rmdir -- \"$1\"; else exec rm -- \"$1\"; fi", "sh", guestPath) { User = "root", Scope = GuestScope.Root };
        return FsAsync($"delete {guestPath}", cmd, cancellationToken);
    }

    /// <summary>Renames a guest file or directory (rename(2): a file at the new path is replaced).</summary>
    public async Task MoveAsync(string guestPath, string newGuestPath, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        CheckPath(newGuestPath);
        // rename(2) directly in the guest: a move to the same path keeps the file, a failed move
        // leaves the destination untouched, and the kernel's errno is reported — none of which a
        // BusyBox rmdir+mv could give.
        var fs = await FileSystemAsync(cancellationToken).ConfigureAwait(false);
        await fs.RenameAsync(guestPath, newGuestPath).ConfigureAwait(false);
    }

    /// <summary>Makes <paramref name="guestPath"/> a symbolic link to <paramref name="target"/>, stored as given.</summary>
    public async Task CreateSymbolicLinkAsync(string guestPath, string target, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        CheckPath(target);
        // symlinkat(2): a name that already exists (a directory included) is EEXIST, never a link made inside it.
        var fs = await FileSystemAsync(cancellationToken).ConfigureAwait(false);
        await fs.CreateSymbolicLinkAsync(target, guestPath).ConfigureAwait(false);
    }

    /// <summary>Makes <paramref name="guestPath"/> a hard link to the file at <paramref name="existingGuestPath"/>.</summary>
    public async Task CreateHardLinkAsync(string guestPath, string existingGuestPath, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        CheckPath(existingGuestPath);
        // linkat(2): same as the symbolic link, a name that exists is EEXIST.
        var fs = await FileSystemAsync(cancellationToken).ConfigureAwait(false);
        await fs.LinkAsync(existingGuestPath, guestPath).ConfigureAwait(false);
    }

    /// <summary>Changes a guest file's permission bits (following a symbolic link).</summary>
    public Task SetModeAsync(string guestPath, UnixFileMode mode, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        return FsAsync($"chmod {guestPath}", new GuestCommand("chmod", Octal(mode), "--", guestPath) { User = "root", Scope = GuestScope.Root }, cancellationToken);
    }

    /// <summary>Changes a guest file's owner and group; a symbolic link is changed itself.</summary>
    public Task SetOwnerAsync(string guestPath, int uid, int gid, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        return FsAsync($"chown {guestPath}", new GuestCommand("chown", "-h", $"{uid}:{gid}", "--", guestPath) { User = "root", Scope = GuestScope.Root }, cancellationToken);
    }

    /// <summary>Sets a guest file's access and modification times (to the second); null leaves one as it is. A symbolic link is changed itself.</summary>
    public async Task SetTimesAsync(string guestPath, DateTimeOffset? accessTime, DateTimeOffset? modifiedTime, CancellationToken cancellationToken = default)
    {
        CheckPath(guestPath);
        if (accessTime is { } a)
            await FsAsync($"touch {guestPath}", new GuestCommand("touch", "-c", "-h", "-a", "-d", "@" + a.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), "--", guestPath) { User = "root", Scope = GuestScope.Root }, cancellationToken).ConfigureAwait(false);
        if (modifiedTime is { } m)
            await FsAsync($"touch {guestPath}", new GuestCommand("touch", "-c", "-h", "-m", "-d", "@" + m.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), "--", guestPath) { User = "root", Scope = GuestScope.Root }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until a server of the guest takes connections at an address: completes once a
    /// connection as <see cref="DialAsync"/> makes it succeeds. Cancel the token to give up.
    /// </summary>
    public async Task WaitForAsync(string network, string address, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            try
            {
                await using var c = await DialAsync(network, address, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (IOException e) when (!Exited)
            {
                // A dial refused as the token is cancelled ends the wait as the cancel does.
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(e.Message, e, cancellationToken);
            }
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Octal(UnixFileMode mode) => Convert.ToString((int)mode & 0xfff, 8);

    private static GuestFileInfo ParseStat(string path, string line)
    {
        var f = line.Split(' ');
        if (f.Length < 13) throw new IOException($"stat {path}: unexpected output '{line}'");
        int raw = int.Parse(f[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var kind = (raw & 0xf000) switch
        {
            0x8000 => GuestFileKind.File,
            0x4000 => GuestFileKind.Directory,
            0xa000 => GuestFileKind.SymbolicLink,
            0x2000 => GuestFileKind.CharacterDevice,
            0x6000 => GuestFileKind.BlockDevice,
            0x1000 => GuestFileKind.Fifo,
            0xc000 => GuestFileKind.Socket,
            _ => GuestFileKind.Other,
        };
        long L(int i) => long.Parse(f[i], CultureInfo.InvariantCulture);
        // %y and %x: "2026-12-13 11:43:40.426150200 +0000": the fraction is in their second word.
        static long Nanos(string hms)
        {
            int dot = hms.IndexOf('.');
            if (dot < 0) return 0;
            var frac = hms[(dot + 1)..].PadRight(9, '0')[..9];
            return long.Parse(frac, CultureInfo.InvariantCulture);
        }
        static DateTimeOffset Time(long secs, long nanos) => DateTimeOffset.FromUnixTimeSeconds(secs).AddTicks(nanos / 100);
        return new GuestFileInfo(path, kind, (UnixFileMode)(raw & 0xfff), L(1),
            Time(L(3), Nanos(f[8])), Time(L(2), Nanos(f[11])), (int)L(4), (int)L(5), (int)L(6));
    }

    private Task FsAsync(string operation, GuestCommand command, CancellationToken ct) => RunFileCommandAsync(operation, command, null, null, ct);

    private async Task<string> FsTextAsync(string operation, GuestCommand command, CancellationToken ct)
    {
        var output = new MemoryStream();
        await RunFileCommandAsync(operation, command, null, output, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    /// <summary>The .NET exception for what the guest's program said.</summary>
    private static IOException MapError(GuestCommandException e)
    {
        // busybox's texts ("No such file or directory") and the copy tool's, which are Go's
        // ("no such file or directory"); the copy tool's exit code also carries the errno.
        string m = e.Message;
        int errno = e.ExitCode is > CopyErrnoBase and < CopyWithoutErrno ? e.ExitCode - CopyErrnoBase : 0;
        if (errno == 2 || m.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase)) return new FileNotFoundException(m, e);
        if (errno == 20 || m.Contains("Not a directory", StringComparison.OrdinalIgnoreCase)) return new DirectoryNotFoundException(m, e);
        if (errno is 1 or 13 || m.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) || m.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase))
            return new IOException(m, new UnauthorizedAccessException(m, e));
        return e;
    }

    // wire.CopyErrnoBase and wire.CopyWithoutErrno of go-linux's guest end.
    private const int CopyErrnoBase = 64;
    private const int CopyWithoutErrno = 255;
}
