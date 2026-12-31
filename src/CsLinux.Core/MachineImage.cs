using Microsoft.Win32.SafeHandles;

namespace CsLinux;

/// <summary>
/// The machine's root file system, read-only, under an overlay that keeps the machine's changes in
/// its memory (go-linux's <c>Image</c>): a distribution the machine boots (<see cref="DistroImage"/>),
/// or an OCI image whose programs it runs (<see cref="Oci.OciImage"/>).
/// </summary>
public abstract class MachineImage
{
    private protected MachineImage() { }

    /// <summary>The image's size in bytes.</summary>
    public abstract long Size { get; }

    /// <summary>A stream of its own over the file system, for one machine's disk.</summary>
    internal abstract Stream OpenFileSystem();

    /// <summary>A stream of its own for one machine's disk: the file system, and what the disk has after it.</summary>
    internal virtual Stream OpenDisk() => OpenFileSystem();
}

/// <summary>
/// A distribution image (go-linux's <c>ImageFile</c>): an erofs or ext4 file system labelled
/// <c>kwroot</c>, as the unkernel project publishes them. The base system's init boots it as the
/// root, under an overlay kept in memory, and runs its init (<c>/usr/local/sbin/kw-init</c>, else
/// <c>/sbin/init</c>), which is to start the session service (<c>/usr/bin/kwbox tty serve</c>).
/// Dispose it after the machines that use it.
/// </summary>
public sealed class DistroImage : MachineImage, IDisposable
{
    private readonly SafeFileHandle _file;

    private DistroImage(SafeFileHandle file, long size)
    {
        _file = file;
        Size = size;
    }

    public override long Size { get; }

    /// <summary>Opens a distribution image file.</summary>
    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    /// <exception cref="InvalidDataException">The file is empty or not a whole number of 512-byte sectors.</exception>
    public static DistroImage Open(string path)
    {
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = RandomAccess.GetLength(file);
        if (size <= 0 || size % 512 != 0)
        {
            file.Dispose();
            throw new InvalidDataException($"{path}: a disk image's size must be a positive multiple of 512 bytes, it is {size}");
        }
        return new DistroImage(file, size);
    }

    internal override Stream OpenFileSystem()
    {
        ObjectDisposedException.ThrowIf(_file.IsClosed, this);
        return new HandleStream(_file, Size);
    }

    public void Dispose() => _file.Dispose();

    /// <summary>A read-only stream of its own over a shared file handle (positional reads).</summary>
    private sealed class HandleStream(SafeFileHandle file, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= length) return 0;
            int n = RandomAccess.Read(file, buffer[..(int)Math.Min(buffer.Length, length - _position)], _position);
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin)
            => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => length + offset };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
