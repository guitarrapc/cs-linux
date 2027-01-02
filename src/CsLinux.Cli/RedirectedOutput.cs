using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CsLinux.Cli;

/// <summary>Nobody reads the pipe a command's output goes to any more (<c>cslinux ... | head</c>).</summary>
internal sealed class ReaderGoneException() : IOException("the reader of the output is gone");

/// <summary>
/// cslinux's own stdout or stderr when it is a file or a pipe. The console's stream drops what a
/// pipe without a reader does not take and says nothing (on Unix and on Windows), so a command
/// that never ends by itself would run for ever; this one throws <see cref="ReaderGoneException"/>.
/// </summary>
internal sealed partial class RedirectedOutput : Stream
{
    private readonly int _fd;
    private readonly nint _handle;

    /// <param name="fd">1 for stdout, 2 for stderr (or, on Unix, any descriptor).</param>
    internal RedirectedOutput(int fd)
    {
        _fd = fd;
        // STD_OUTPUT_HANDLE is -11, STD_ERROR_HANDLE -12.
        if (OperatingSystem.IsWindows()) _handle = GetStdHandle(-10 - fd);
    }

    /// <summary>cslinux's stdout (1) or stderr (2): a terminal's stays the console's.</summary>
    public static Stream Open(int fd) => fd == 1
        ? Console.IsOutputRedirected ? new RedirectedOutput(1) : Console.OpenStandardOutput()
        : Console.IsErrorRedirected ? new RedirectedOutput(2) : Console.OpenStandardError();

    public override void Write(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int n = OperatingSystem.IsWindows() ? WriteWindows(data) : WriteUnix(data);
            data = data[n..];
        }
    }

    private int WriteUnix(ReadOnlySpan<byte> data)
    {
        const int EINTR = 4, EPIPE = 32;
        const short POLLOUT = 4;
        // macOS's own number, and Linux's.
        int again = OperatingSystem.IsMacOS() ? 35 : 11;
        while (true)
        {
            nint n = WriteFd(_fd, data, (nuint)data.Length);
            if (n >= 0) return (int)n;
            int error = Marshal.GetLastPInvokeError();
            if (error == EPIPE) throw new ReaderGoneException();
            if (error == again)
            {
                // Another holder of the same pipe made it non-blocking: wait for room.
                var wait = new PollFd { Fd = _fd, Events = POLLOUT };
                _ = Poll(ref wait, 1, -1);
            }
            else if (error != EINTR)
            {
                throw new IOException("writing the output: " + Marshal.GetPInvokeErrorMessage(error));
            }
        }
    }

    private int WriteWindows(ReadOnlySpan<byte> data)
    {
        const int ERROR_BROKEN_PIPE = 109, ERROR_NO_DATA = 232, ERROR_PIPE_NOT_CONNECTED = 233;
        if (WriteFile(_handle, data, data.Length, out int n, 0)) return n;
        int error = Marshal.GetLastPInvokeError();
        if (error is ERROR_BROKEN_PIPE or ERROR_NO_DATA or ERROR_PIPE_NOT_CONNECTED) throw new ReaderGoneException();
        throw new IOException("writing the output: " + new Win32Exception(error).Message);
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Flush() { }
    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events, Revents;
    }

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint WriteFd(int fd, ReadOnlySpan<byte> data, nuint count);

    // nfds_t is 64 bits on Linux and 32 on macOS: the register's low half is right for both.
    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(ref PollFd fds, nuint count, int timeout);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int which);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(nint file, ReadOnlySpan<byte> data, int count, out int written, nint overlapped);
}

/// <summary>
/// Carries a command's output to cslinux's own, and ends the command when nobody takes it: as a
/// shell's pipe does, with SIGPIPE at the first output that finds no reader. The signal is the
/// host's stand-in for a failed write, which the guest does not see, so a program that ignores it
/// (Python, Node.js) is stopped as Ctrl-C stops it at the first output after <see cref="Patience"/>. One that writes nothing
/// more goes on to its own end.
/// </summary>
/// <param name="signal">Sends the command a signal, by its name.</param>
/// <param name="stop">Stops the command: its stop signal, then SIGKILL.</param>
internal sealed class CommandOutput(Action<string> signal, Action stop)
{
    /// <summary>How long after the SIGPIPE a command may still write.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>The exit code of a command SIGPIPE ended (128 + 13).</summary>
    public const int ReaderGoneCode = 141;

    private readonly object _lock = new();
    private long _signaled = -1;

    /// <summary>Whether the command had to be stopped after the SIGPIPE.</summary>
    public bool Stopped { get; private set; }

    /// <summary>
    /// Copies until the command's stream ends; what nobody takes is dropped, so that the command is
    /// never held up. An error other than a gone reader (a full disk) ends the command the same way
    /// and is thrown at the end. A write waits for as long as the output's reader takes nothing, so each
    /// stream has a thread of its own: neither the caller, the other stream nor the pool waits with it.
    /// </summary>
    public Task CopyAsync(Stream from, Stream to)
        => Task.Factory.StartNew(() => Copy(from, to), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Copy(Stream from, Stream to)
    {
        var buffer = new byte[81920];
        IOException? error = null;
        int n;
        while ((n = from.Read(buffer)) > 0)
        {
            try
            {
                if (error is null) to.Write(buffer.AsSpan(0, n));
            }
            catch (IOException e)
            {
                error = e;
            }
            if (error is not null) Lost();
        }
        if (error is not null and not ReaderGoneException) throw error;
    }

    private void Lost()
    {
        bool first;
        lock (_lock)
        {
            first = _signaled < 0;
            if (first) _signaled = Environment.TickCount64;
            else if (Stopped || Environment.TickCount64 - _signaled < Patience.TotalMilliseconds) return;
            else Stopped = true;
        }
        if (first) signal("PIPE");
        else stop();
    }
}
