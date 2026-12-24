using Microsoft.Win32.SafeHandles;

namespace CsLinux.Cli;

/// <summary>
/// A file a command writes whole (<c>-o FILE</c>): it gets its name only once it is complete, so a
/// write that fails leaves the file that was there as it was, and no other file beside it.
/// </summary>
internal static class OutputFile
{
    /// <summary>
    /// Writes <paramref name="path"/>. A file that is replaced keeps its permissions, and one that
    /// cannot be written is not replaced; a link stays, and the file it names is written. What is
    /// not a file (a pipe, /dev/null, /dev/stdout) is written to as it is.
    /// </summary>
    public static void Write(string path, Action<Stream> write)
    {
        if (!OperatingSystem.IsWindows() && path is "/dev/stdout" or "/dev/stderr")
        {
            // Opened by name, a stream that is redirected to a file would start at that file's beginning.
            using var stream = path == "/dev/stdout" ? Console.OpenStandardOutput() : Console.OpenStandardError();
            write(stream);
            return;
        }
        string target = Path.GetFullPath(path);
        if (new FileInfo(target).LinkTarget != null) target = File.ResolveLinkTarget(target, returnFinalTarget: true)!.FullName;

        bool exists = false;
        try
        {
            // Not truncated: this tells whether the file can be written, and what it is.
            using var existing = File.OpenHandle(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            if (existing.Type != FileHandleType.RegularFile)
            {
                using var stream = new FileStream(existing, FileAccess.Write, bufferSize: 0);
                write(stream);
                return;
            }
            exists = true;
        }
        catch (FileNotFoundException)
        {
        }

        string part = Path.Combine(Path.GetDirectoryName(target)!, $".cslinux-{Guid.NewGuid():N}.part");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (exists && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(part, options))
            {
                write(file);
                if (exists && !OperatingSystem.IsWindows()) File.SetUnixFileMode(file.SafeFileHandle, File.GetUnixFileMode(target));
            }
            File.Move(part, target, overwrite: true);
        }
        catch (ArgumentOutOfRangeException e)
        {
            // What FileStream.SetLength throws for a size the file system does not take.
            throw new IOException($"{path}: the file is too large for its file system", e);
        }
        finally
        {
            File.Delete(part);
        }
    }
}
