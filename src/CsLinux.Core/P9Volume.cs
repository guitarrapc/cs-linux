namespace CsLinux;

/// <summary>
/// The names on one volume of the host, or of one file system that has none. The mounts of a machine
/// are answered in parallel and may show the same files, so a request that looks at a file, works on
/// it and notes something of it (<see cref="P9Owners"/>) holds the names of its volume meanwhile.
/// </summary>
/// <remarks>
/// Names of other volumes cannot be of the same files, and their requests do not wait. The volume is
/// the one of the directory a name is in: it has all names of a file. What the host itself does to
/// the files is not held back.
/// </remarks>
internal sealed class P9Volume
{
    private readonly ReaderWriterLockSlim _names = new();

    /// <summary>
    /// Until the end of this no request makes a new file, removes or replaces a name, or gives a file to another owner. Any
    /// number may hold it, to find files. A hard link, another name of a file whose owner is known, is made under it too.
    /// </summary>
    public Held Keep()
    {
        _names.EnterReadLock();
        return new(_names, taking: false);
    }

    /// <summary>For a request that makes a new file, removes or replaces a name, or changes an owner: until the end of this no other one holds names of the volume.</summary>
    public Held Take()
    {
        _names.EnterWriteLock();
        return new(_names, taking: true);
    }

    /// <summary>The hold of a request, ended by the thread that began it. The default one holds nothing.</summary>
    internal readonly ref struct Held(ReaderWriterLockSlim? names, bool taking)
    {
        public void Dispose()
        {
            if (taking) names?.ExitWriteLock();
            else names?.ExitReadLock();
        }
    }
}
