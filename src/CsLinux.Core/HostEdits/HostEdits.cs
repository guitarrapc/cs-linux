using System.Buffers.Binary;
using System.Text;

namespace CsLinux;

/// <summary>
/// Tells the guest's programs of what the host changes in a mounted directory.
/// </summary>
/// <remarks>
/// A guest's kernel tells its watchers (inotify, fanotify) of changes that go through it, and a
/// change of the host does not; 9P has no way to tell it of one. So a small program in the guest
/// (repeat.c) makes the same change again on the mount, as a user the file server knows: the
/// server says yes and touches nothing, and the kernel, for which the change is one like any other,
/// tells the watchers and drops what it had cached.
///
/// Nothing runs in the guest until there is a first change to tell, and nothing is repeated while no
/// program of the guest watches anything.
/// </remarks>
internal sealed class HostEdits(Func<CancellationToken, Task<GuestProcess>> start, CancellationToken stop)
{
    private const int EPERM = 1, ENOENT = 2, EEXIST = 17;
    /// <summary>How long the guest's kernel believes that a name is not there (kw9p's metatimeout), and a little.</summary>
    private static readonly TimeSpan s_believed = TimeSpan.FromMilliseconds(1100);
    /// <summary>After this many ends of the guest's program nothing is told any more: something there does not want it.</summary>
    private const int MaxStarts = 5;
    /// <summary>The longest path a system call takes.</summary>
    private const int MaxPath = 4095;

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Dictionary<ShareWatch, (byte Number, string GuestPath)> _shares = [];
    private GuestProcess? _program;
    private readonly HashSet<ShareWatch> _opened = [];
    private int _starts;
    private Repeat? _current;

    /// <summary>The change being repeated, for the file server's answers.</summary>
    public Repeat? Current => Volatile.Read(ref _current);

    /// <summary>Told of each change repeated and what came of it, for the tests.</summary>
    internal static Action<string>? Told;

    /// <summary>The program's executable.</summary>
    internal static byte[] Executable()
    {
        using var s = typeof(HostEdits).Assembly.GetManifestResourceStream("CsLinux.repeat")!;
        var b = new byte[s.Length];
        s.ReadExactly(b);
        return b;
    }

    /// <summary>Watches a directory mounted at a path of the guest; null if there are too many.</summary>
    public ShareWatch? Add(HostDirFs fs, string guestPath)
    {
        if (_shares.Count > byte.MaxValue) return null;
        var share = new ShareWatch(fs, TellAsync);
        _shares[share] = ((byte)_shares.Count, guestPath);
        return share;
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(CoreTaskBuilder))]
    private async Task TellAsync(IReadOnlyList<Repeat> changes)
    {
        await _turn.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            if (_program is null)
            {
                if (_starts >= MaxStarts) return;
                _starts++;
                _program = await start(stop).ConfigureAwait(false);
                _opened.Clear();
            }
            if (await AskAsync((byte)'q', 0, "", "", 0, 0).ConfigureAwait(false) != 0) return; // nobody watches
            foreach (var c in changes) await TellAsync(c).ConfigureAwait(false);
        }
        catch (IOException)
        {
            var p = _program;
            _program = null;
            if (p is not null) await p.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            Volatile.Write(ref _current, null);
            _turn.Release();
        }
    }

    private async ValueTask TellAsync(Repeat c)
    {
        int errno = await RepeatAsync(c).ConfigureAwait(false);
        Told?.Invoke($"{(char)c.Kind} {c.From} {c.Path}: errno {errno}, done {c.Done}");
        switch (c.Kind)
        {
            case RepeatKind.MakeFile when errno == EEXIST:
                // A program of the guest found the new file before its kernel was told of it.
                await RepeatAsync(new Repeat(c.Share, RepeatKind.Write, c.Path) { Now = c.Now }).ConfigureAwait(false);
                break;
            case RepeatKind.MakeDirectory when errno == EEXIST:
                await RepeatAsync(new Repeat(c.Share, RepeatKind.Attributes, c.Path) { Now = c.Now }).ConfigureAwait(false);
                break;
            case RepeatKind.Move when !c.Done:
                // Likewise: the kernel knows the file by its new name already, or the old one is gone for it. That is so
                // when the file moved on while it was being told as new. What it replaced is there, and is told as such.
                await TellAsync(c is { Before: not null, MadeUp: false } ? c.Share.Replace(c.Path, c.Now, c.Before) : c.Share.Make(c.Path, c.Now)).ConfigureAwait(false);
                if (c.MadeUp) break;
                await TellAsync(new Repeat(c.Share, c.Now.Type == P9FileType.Dir ? RepeatKind.RemoveDirectory : RepeatKind.Remove, c.From!) { Before = c.Now }).ConfigureAwait(false);
                break;
            case RepeatKind.Remove or RepeatKind.RemoveDirectory when errno == ENOENT && !c.Done:
                // The kernel was told of a missing name, and believes that for a while.
                _ = RemoveLaterAsync(c);
                break;
        }
    }

    /// <summary>Tells a removal again when the guest's kernel asks for the name again, if it is still gone.</summary>
    private async Task RemoveLaterAsync(Repeat c)
    {
        try
        {
            await Task.Delay(s_believed, stop).ConfigureAwait(false);
            await _turn.WaitAsync(stop).ConfigureAwait(false);
            try
            {
                if (_program is not null && c.Share.IsGone(c.Path)) await RepeatAsync(c).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _current, null);
                _turn.Release();
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The machine stopped, or the program ended: the next change finds out.
        }
    }

    private async ValueTask<int> RepeatAsync(Repeat c)
    {
        var (number, guestPath) = _shares[c.Share];
        if (_opened.Add(c.Share))
        {
            int errno = await AskAsync((byte)'m', number, guestPath, "", 0, 0).ConfigureAwait(false);
            if (errno != 0)
            {
                // The guest took the mount away. If it makes one again, the next change finds it.
                _opened.Remove(c.Share);
                return EPERM;
            }
        }
        Volatile.Write(ref _current, c);
        // The last byte goes with a write, after a 1 that says it does.
        if (c.Kind == RepeatKind.Write)
            return await AskAsync((byte)c.Kind, number, c.Path[1..], c.Share.LastByte(c.Path, c.Now.Size) is { } last ? [1, last] : [], 0, c.Now.Size).ConfigureAwait(false);
        string first = c.From ?? c.Path, second = c.From is null ? c.LinkTarget : c.Path[1..];
        return await AskAsync((byte)c.Kind, number, first[1..], second, c.Now.Mode & 0xFFF, c.Now.Size).ConfigureAwait(false);
    }

    private ValueTask<int> AskAsync(byte kind, byte mount, string path, string path2, uint mode, ulong size)
        => AskAsync(kind, mount, path, Encoding.UTF8.GetBytes(path2), mode, size);

    /// <summary>One request of repeat.c and its answer.</summary>
    private async ValueTask<int> AskAsync(byte kind, byte mount, string path, byte[] path2, uint mode, ulong size)
    {
        int a = Encoding.UTF8.GetByteCount(path), b = path2.Length;
        if (a > MaxPath || b > MaxPath) return EPERM;
        var q = new byte[24 + a + b];
        q[0] = kind;
        q[1] = mount;
        BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(2), (ushort)a);
        BinaryPrimitives.WriteUInt16LittleEndian(q.AsSpan(4), (ushort)b);
        BinaryPrimitives.WriteUInt32LittleEndian(q.AsSpan(8), mode);
        BinaryPrimitives.WriteUInt64LittleEndian(q.AsSpan(16), size);
        Encoding.UTF8.GetBytes(path, q.AsSpan(24));
        path2.CopyTo(q.AsSpan(24 + a));
        _program!.WriteStdin(q);
        var answer = new byte[4];
        await _program.Stdout.ReadExactlyAsync(answer, stop).ConfigureAwait(false);
        return BinaryPrimitives.ReadInt32LittleEndian(answer);
    }
}
