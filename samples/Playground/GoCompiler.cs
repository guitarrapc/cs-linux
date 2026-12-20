using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Playground;

/// <summary>
/// Builds Go on the host with the host's go command, for linux/arm64 with cgo off: a static binary
/// the guest runs as it is. The build cache is shared between builds, the module proxy is off.
/// </summary>
public sealed partial class GoCompiler(string goCommand, string cacheDirectory)
{
    public static string? Find()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Append("/usr/local/go/bin"))
        {
            var path = Path.Combine(dir, OperatingSystem.IsWindows() ? "go.exe" : "go");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>The go command's version, such as go1.24.7.</summary>
    public string Version()
    {
        try
        {
            var psi = new ProcessStartInfo(goCommand, ["env", "GOVERSION"]) { RedirectStandardOutput = true, RedirectStandardError = true };
            psi.Environment["GOTOOLCHAIN"] = "local";
            using var p = Process.Start(psi)!;
            string version = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return p.ExitCode == 0 && version.Length > 0 ? version : "go";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "go";
        }
    }

    public async Task<CompileResult> BuildAsync(string source, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var dir = Directory.CreateTempSubdirectory("pg-go-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "prog.go"), source, ct);
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "go.mod"), "module play\n\ngo 1.22\n", ct);
            var (code, _, err) = await GoAsync(dir.FullName, ct, "build", "-trimpath", "-ldflags=-s -w", "-o", "prog", ".");
            byte[]? binary = code == 0 ? await File.ReadAllBytesAsync(Path.Combine(dir.FullName, "prog"), ct) : null;
            return new CompileResult(binary, code == 0 ? [] : ParseErrors(err), Stopwatch.GetElapsedTime(start));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    /// <summary>The arm64 assembly the Go compiler made for the program's own package (go build -gcflags=-S).</summary>
    public async Task<(string Text, IReadOnlyList<Diagnostic> Errors)> AssemblyAsync(string source, CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory("pg-go-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "prog.go"), source, ct);
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "go.mod"), "module play\n\ngo 1.22\n", ct);
            var (code, _, err) = await GoAsync(dir.FullName, ct, "build", "-trimpath", "-gcflags=-S", "-o", "prog", ".");
            if (code != 0) return ("", ParseErrors(err));
            // Only the functions (STEXT) and their instructions: not the data symbols, the hex dumps,
            // the relocations or the PCDATA/FUNCDATA bookkeeping.
            var lines = new List<string>();
            foreach (var l in err.Split('\n'))
            {
                if (Regex.IsMatch(l, @"^\S+ STEXT")) { if (lines.Count > 0) lines.Add(""); lines.Add(l); }
                else if (Regex.IsMatch(l, @"^\t0x[0-9a-f]+ \d+ \(") && !l.Contains("\tPCDATA\t", StringComparison.Ordinal) && !l.Contains("\tFUNCDATA\t", StringComparison.Ordinal))
                    lines.Add(l.Replace("(play/", "(", StringComparison.Ordinal));
            }
            return (string.Join('\n', lines), []);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    public async Task<(string Text, IReadOnlyList<Diagnostic> Errors)> FormatAsync(string source, CancellationToken ct)
    {
        var gofmt = Path.Combine(Path.GetDirectoryName(goCommand)!, OperatingSystem.IsWindows() ? "gofmt.exe" : "gofmt");
        var psi = new ProcessStartInfo(gofmt) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        await p.StandardInput.WriteAsync(source);
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return p.ExitCode == 0 ? (await o, []) : (source, ParseErrors((await e).Replace("<standard input>", "./prog.go")));
    }

    private async Task<(int Code, string Out, string Err)> GoAsync(string dir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo(goCommand, args)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["GOOS"] = "linux";
        psi.Environment["GOARCH"] = "arm64";
        psi.Environment["CGO_ENABLED"] = "0";
        psi.Environment["GOCACHE"] = cacheDirectory;
        psi.Environment["GOPROXY"] = "off";
        psi.Environment["GOFLAGS"] = "-mod=mod";
        psi.Environment["GOTOOLCHAIN"] = "local";
        using var p = Process.Start(psi)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var kill = timeout.Token.Register(() => { try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        var o = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var e = p.StandardError.ReadToEndAsync(CancellationToken.None);
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, await o, await e);
    }

    [GeneratedRegex(@"^\./prog\.go:(\d+):(\d+): (.*)$", RegexOptions.Multiline)]
    private static partial Regex ErrorLine();

    private static List<Diagnostic> ParseErrors(string output)
    {
        var list = ErrorLine().Matches(output)
            .Select(m => new Diagnostic("go", "error", m.Groups[3].Value, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value) + 1))
            .ToList();
        if (list.Count == 0 && output.Trim().Length > 0)
            list.Add(new Diagnostic("go", "error", output.Trim(), 1, 1, 1, 1));
        return list;
    }
}
