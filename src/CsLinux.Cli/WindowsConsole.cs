using System.Runtime.InteropServices;
using System.Runtime.Versioning;

/// <summary>
/// Raw mode for a Windows console, as <c>stty raw -echo</c> elsewhere: keys reach the guest as
/// typed (Ctrl-C too, and the arrow keys as VT sequences), and the guest's output, UTF-8 with VT
/// sequences, is shown as a terminal shows it.
/// </summary>
[SupportedOSPlatform("windows")]
static partial class WindowsConsole
{
    private const uint EnableProcessedInput = 0x1, EnableLineInput = 0x2, EnableEchoInput = 0x4, EnableVirtualTerminalInput = 0x200;
    private const uint EnableProcessedOutput = 0x1, EnableVirtualTerminalProcessing = 0x4, DisableNewlineAutoReturn = 0x8;
    private const int StdInputHandle = -10, StdOutputHandle = -11;
    private const uint Utf8CodePage = 65001;

    private static bool s_raw, s_output;
    private static uint s_inMode, s_outMode, s_inCodePage, s_outCodePage;

    public static bool TryEnterRaw()
    {
        if (s_raw) return true;
        nint input = GetStdHandle(StdInputHandle), output = GetStdHandle(StdOutputHandle);
        if (!GetConsoleMode(input, out s_inMode)) return false;
        if (!SetConsoleMode(input, (s_inMode & ~(EnableProcessedInput | EnableLineInput | EnableEchoInput)) | EnableVirtualTerminalInput)) return false;
        s_output = GetConsoleMode(output, out s_outMode)
            && SetConsoleMode(output, s_outMode | EnableProcessedOutput | EnableVirtualTerminalProcessing | DisableNewlineAutoReturn);
        s_inCodePage = GetConsoleCP();
        s_outCodePage = GetConsoleOutputCP();
        SetConsoleCP(Utf8CodePage);
        SetConsoleOutputCP(Utf8CodePage);
        s_raw = true;
        return true;
    }

    public static void Restore()
    {
        if (!s_raw) return;
        s_raw = false;
        SetConsoleMode(GetStdHandle(StdInputHandle), s_inMode);
        if (s_output) SetConsoleMode(GetStdHandle(StdOutputHandle), s_outMode);
        SetConsoleCP(s_inCodePage);
        SetConsoleOutputCP(s_outCodePage);
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int handle);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint handle, out uint mode);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint handle, uint mode);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleCP();

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleOutputCP();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleCP(uint codePage);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleOutputCP(uint codePage);
}
