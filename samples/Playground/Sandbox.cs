using System.Diagnostics;
using System.Text;
using CsLinux;
using CsLinux.Oci;

namespace Playground;

/// <summary>How a program ran in the guest.</summary>
public sealed record RunResult(string Stdout, string Stderr, int? ExitCode, string? Error, TimeSpan Elapsed, TimeSpan Restore);

/// <summary>Limits and the guest CPU for a sandbox.</summary>
public sealed class SandboxOptions
{
    /// <summary>How the guest's code runs. The interpreter by default: the block JIT has the host compile code the guest chose.</summary>
    public GuestJit Jit { get; set; } = GuestJit.None;
    /// <summary>The time a program may run.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>The output a program may write, standard output and error together.</summary>
    public int MaxOutputBytes { get; set; } = 64 * 1024;
    /// <summary>Programs that run at once; others wait.</summary>
    public int MaxConcurrent { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
}

/// <summary>
/// A machine saved once it was ready, and restored for every program: each program gets a machine
/// of its own, which is thrown away after it. The machine reaches nothing of the host (a default
/// <see cref="MachineConfig"/>: no mounts, no network, no host programs).
/// </summary>
public abstract class Sandbox(SandboxOptions options) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(options.MaxConcurrent);
    protected SandboxOptions Options { get; } = options;
    protected MachineSnapshot? Snapshot { get; set; }
    protected MachineImage? Image { get; set; }

    /// <summary>The program in the guest that hands the program over and runs it; reads the program on its standard input.</summary>
    protected abstract GuestCommand[] Commands();

    /// <summary>Runs one program in a machine restored from the snapshot.</summary>
    public async Task<RunResult> RunAsync(byte[] program, CancellationToken cancellationToken)
    {
        var snapshot = Snapshot ?? throw new InvalidOperationException("the sandbox is not ready");
        await _slots.WaitAsync(cancellationToken);
        try
        {
            var start = Stopwatch.GetTimestamp();
            using var vm = Machine.Restore(snapshot, new MachineConfig { Image = Image, Jit = Options.Jit });
            var running = vm.RunAsync(CancellationToken.None);
            var restored = Stopwatch.GetElapsedTime(start);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Options.Timeout);
            var output = new Output(Options.MaxOutputBytes);
            int? exit = null;
            string? error = null;
            try
            {
                var commands = Commands();
                for (int i = 0; i < commands.Length; i++)
                {
                    exit = await RunOneAsync(vm, commands[i], i == 0 ? program : null, output, i == commands.Length - 1, timeout.Token);
                    if (exit != 0) break;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                exit = null;
                error = $"The program ran longer than {Options.Timeout.TotalSeconds:0} seconds and was stopped.";
            }
            catch (InvalidOperationException e) when (vm.Exited)
            {
                exit = null;
                error = $"The machine stopped: {e.Message}";
            }
            if (output.Exceeded) error ??= $"The program wrote more than {Options.MaxOutputBytes / 1024} KiB and was stopped.";
            return new RunResult(output.Stdout, output.Stderr, exit, error, Stopwatch.GetElapsedTime(start), restored);
        }
        finally
        {
            _slots.Release();
        }
    }

    private static async Task<int?> RunOneAsync(Machine vm, GuestCommand command, byte[]? stdin, Output output, bool keep, CancellationToken ct)
    {
        await using var p = await vm.StartProcessAsync(command, ct);
        if (stdin is not null) p.WriteStdin(stdin);
        p.CloseStdin();
        using var kill = ct.Register(() => { try { p.Signal("KILL"); } catch (IOException) { } });
        var stdout = Task.Run(() => output.Read(p.Stdout, error: false, keep, () => p.Signal("KILL")), CancellationToken.None);
        var stderr = Task.Run(() => output.Read(p.Stderr, error: true, keep, () => p.Signal("KILL")), CancellationToken.None);
        var status = await p.Exited.WaitAsync(ct);
        await Task.WhenAll(stdout, stderr).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return status.Signal != 0 ? 128 + status.Signal : status.ExitCode;
    }

    public virtual void Dispose() => _slots.Dispose();

    /// <summary>The output of a run: kept up to a limit; past it the program is killed.</summary>
    private sealed class Output(int limit)
    {
        private readonly StringBuilder _out = new(), _err = new();
        private int _left = limit;
        private int _exceeded;
        public bool Exceeded => Volatile.Read(ref _exceeded) != 0;
        public string Stdout { get { lock (_out) return _out.ToString(); } }
        public string Stderr { get { lock (_err) return _err.ToString(); } }

        public void Read(Stream s, bool error, bool keep, Action kill)
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[8192];
            var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            int n;
            while ((n = s.Read(bytes)) > 0)
            {
                if (!keep && !error) continue;
                if (Interlocked.Add(ref _left, -n) < 0)
                {
                    if (Interlocked.Exchange(ref _exceeded, 1) == 0) { try { kill(); } catch (IOException) { } }
                    continue;
                }
                int c = decoder.GetChars(bytes, 0, n, chars, 0);
                var sb = error ? _err : _out;
                lock (sb) sb.Append(chars, 0, c);
            }
        }
    }
}

/// <summary>
/// .NET programs: the guest runs mcr.microsoft.com/dotnet/runtime, where a runner (Runner/Runner.cs)
/// was started and warmed up before the snapshot, so a program costs no runtime startup.
/// </summary>
public sealed class DotnetSandbox : Sandbox
{
    public const string DefaultImage = "mcr.microsoft.com/dotnet/runtime:11.0";
    private const string Dir = "/tmp/pg";

    private DotnetSandbox(SandboxOptions options) : base(options) { }

    /// <param name="disassemble">
    /// A sandbox for the JIT Asm view: the runtime starts with DOTNET_JitDisasm and without tiering
    /// (what the program would run once warm), and the runner only has the JIT compile the
    /// program's methods; the listings come on the standard output.
    /// </param>
    public static async Task<DotnetSandbox> CreateAsync(SandboxOptions options, CSharpCompiler compiler, string imageReference, bool disassemble, ILogger log, CancellationToken ct)
    {
        string name = disassemble ? "dotnet (JIT asm)" : "dotnet";
        var sandbox = new DotnetSandbox(options);
        var sw = Stopwatch.StartNew();
        var image = await OciImage.PullAsync(imageReference, cancellationToken: ct);
        sandbox.Image = image;
        log.LogInformation("{Name}: image {Image} ready in {Elapsed}", name, imageReference, sw.Elapsed);

        // The runner and the program it warms up with, compiled like every program.
        string runnerSource;
        using (var s = typeof(DotnetSandbox).Assembly.GetManifestResourceStream("Runner.cs")!)
        using (var r = new StreamReader(s)) runnerSource = r.ReadToEnd();
        var runner = compiler.Compile(runnerSource, release: true, assemblyName: "runner");
        if (!runner.Success) throw new InvalidOperationException("the runner does not compile: " + string.Join("; ", runner.Diagnostics.Select(d => d.Message)));
        var warmup = compiler.Compile(Samples.CSharpWarmup, release: false);
        if (!warmup.Success) throw new InvalidOperationException("the warm-up program does not compile");
        int major = Environment.Version.Major;
        string runtimeConfig = "{\"runtimeOptions\":{\"tfm\":\"net" + major + ".0\",\"framework\":{\"name\":\"Microsoft.NETCore.App\",\"version\":\"" + major +
            ".0.0\"},\"rollForward\":\"LatestMajor\",\"configProperties\":{\"System.Globalization.Invariant\":true}}}";

        using var vm = new Machine(new MachineConfig { Image = image, MemoryBytes = 512UL << 20, Jit = options.Jit });
        _ = vm.RunAsync(CancellationToken.None);
        await vm.CreateDirectoryAsync("/opt/pg", parents: true, cancellationToken: ct);
        await vm.WriteFileAsync("/opt/pg/runner.dll", runner.Assembly, ct);
        await vm.WriteFileAsync("/opt/pg/runner.runtimeconfig.json", Encoding.UTF8.GetBytes(runtimeConfig), ct);
        await vm.WriteFileAsync("/opt/pg/warmup.dll", warmup.Assembly, ct);
        // The runner's FIFOs, in a directory of the unprivileged user (app, uid 1654, in the .NET images).
        var setup = await vm.ExecAsync(new GuestCommand("sh", "-c",
            $"mkdir -p {Dir} && cd {Dir} && mkfifo req out err && chown -R app:app {Dir} && chmod 644 /opt/pg/*"));
        if (setup.ExitCode != 0) throw new InvalidOperationException("guest setup failed: " + setup.Stderr);
        // Started apart from the session, so that it lives on with no host end: a restored machine
        // has none of the saved machine's sessions.
        var start = await vm.ExecAsync(new GuestCommand("sh", "-c",
            (disassemble ? "DOTNET_JitDisasm='*' DOTNET_JitDisasmDiffable=1 DOTNET_TieredCompilation=0 " : "") +
            $"setsid dotnet /opt/pg/runner.dll {Dir} /opt/pg/warmup.dll {(disassemble ? "--prepare" : "")} </dev/null >/dev/null 2>{Dir}/runner.log &")
        { User = "app" });
        if (start.ExitCode != 0) throw new InvalidOperationException("the runner did not start: " + start.Stderr);
        while (!await vm.ExistsAsync($"{Dir}/ready", ct))
        {
            if (sw.Elapsed > TimeSpan.FromMinutes(10)) throw new TimeoutException("the runner did not get ready");
            await Task.Delay(200, ct);
        }
        // Let it get to its open of the request FIFO.
        await Task.Delay(500, ct);
        var snapshotStart = sw.Elapsed;
        sandbox.Snapshot = await vm.SnapshotAsync(ct);
        log.LogInformation("{Name}: runner warmed up and saved ({Mib} MiB) after {Elapsed}; snapshot took {Snap} ms",
            name, sandbox.Snapshot.StoredBytes >> 20, sw.Elapsed, (sw.Elapsed - snapshotStart).TotalMilliseconds);
        return sandbox;
    }

    protected override GuestCommand[] Commands() =>
    [
        // As root: hand the program to the runner and relay its output. The runner runs it as app.
        new GuestCommand("sh", "-c",
            $"cat > {Dir}/program.dll && chmod 644 {Dir}/program.dll && echo {Dir}/program.dll > {Dir}/req && " +
            $"{{ cat {Dir}/err >&2 & cat {Dir}/out; wait; }}; " +
            $"if [ -f {Dir}/status ]; then exit \"$(cat {Dir}/status)\"; else exit 255; fi"),
    ];

    public override void Dispose()
    {
        (Image as IDisposable)?.Dispose();
        base.Dispose();
    }
}

/// <summary>
/// Go programs: built on the host for linux/arm64 (static), run in the base system as nobody, as
/// the go-linux playground does.
/// </summary>
public sealed class GoSandbox : Sandbox
{
    private GoSandbox(SandboxOptions options) : base(options) { }

    public static async Task<GoSandbox> CreateAsync(SandboxOptions options, ILogger log, CancellationToken ct)
    {
        var sandbox = new GoSandbox(options);
        var sw = Stopwatch.StartNew();
        using var vm = new Machine(new MachineConfig { Jit = options.Jit });
        _ = vm.RunAsync(CancellationToken.None);
        // The base system has only root: add nobody, whom programs run as (as in the go-linux playground).
        var setup = await vm.ExecAsync("sh", "-c",
            "grep -q '^nobody:' /etc/passwd || echo 'nobody:x:65534:65534:nobody:/tmp:/bin/false' >> /etc/passwd; " +
            "grep -q '^nogroup:' /etc/group || echo 'nogroup:x:65534:' >> /etc/group");
        if (setup.ExitCode != 0) throw new InvalidOperationException("guest setup failed: " + setup.Stderr);
        sandbox.Snapshot = await vm.SnapshotAsync(ct);
        log.LogInformation("go: base system saved ({Mib} MiB) after {Elapsed}", sandbox.Snapshot.StoredBytes >> 20, sw.Elapsed);
        return sandbox;
    }

    protected override GuestCommand[] Commands() =>
    [
        new GuestCommand("sh", "-c", "cat > /tmp/prog && chmod 755 /tmp/prog"),
        new GuestCommand("/tmp/prog") { User = "nobody", Dir = "/tmp" },
    ];
}
