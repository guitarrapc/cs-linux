// A program that embeds cs-linux, for scripts/bench/embed.sh and scripts/bench/regress.sh. One
// machine per process, as a function's cold start runs it; times are measured from Main.
//
//   embed                      new Machine, RunAsync, the first ExecAsync's output, a second ExecAsync.
//                              Prints "FIRST_MS SECOND_MS".
//   embed cpu interp|block     a booted machine (untimed) runs CPU-bound guest work: a shell loop and
//                              sha256sum of 250 KB, with the guest JIT off or --jit=block's.
//                              Prints "WORK_MS CPU_MS" (CPU_MS: the whole process's CPU time).
//   embed web-pull IMAGE DIR   pulls IMAGE (arm64) to DIR/web.img.
//   embed web-prepare DIR      boots DIR/web.img (an image converted as OciImage.WriteTo writes it),
//                              starts its server and saves DIR/web.snap with it listening on :80.
//   embed web DIR              restores DIR/web.snap and publishes :80 (a Lambda Web Function's cold
//                              start). Prints "FIRST_MS SECOND_MS": the first and a second HTTP 200.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using CsLinux;
using CsLinux.Oci;

var sw = Stopwatch.StartNew();
switch (args)
{
    case []:
    {
        using var vm = new Machine(new MachineConfig());
        _ = vm.RunAsync();
        var r = await vm.ExecAsync("sh", "-c", "uname -m");
        double first = sw.Elapsed.TotalMilliseconds;
        if (r.Stdout.Trim() != "aarch64") throw new InvalidOperationException($"unexpected output: {r.Stdout}");
        sw.Restart();
        await vm.ExecAsync("true");
        Console.WriteLine($"{first:F1} {sw.Elapsed.TotalMilliseconds:F1}");
        return 0;
    }
    case ["cpu", var jit]:
    {
        using var vm = new Machine(new MachineConfig { BootTemplate = false, Jit = jit == "block" ? GuestJit.BasicBlock : GuestJit.None });
        _ = vm.RunAsync();
        await vm.ExecAsync("true");
        var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
        sw.Restart();
        var r = await vm.ExecAsync("sh", "-c", "i=0; while [ $i -lt 10000 ]; do i=$((i+1)); done; head -c 250000 /dev/zero | sha256sum");
        double work = sw.Elapsed.TotalMilliseconds;
        if (!r.Stdout.StartsWith("2a60e853", StringComparison.Ordinal)) throw new InvalidOperationException($"unexpected output: {r.Stdout} {r.Stderr}");
        Console.WriteLine($"{work:F1} {(Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds:F1}");
        return 0;
    }
    case ["web-pull", var reference, var dir]:
    {
        Directory.CreateDirectory(dir);
        using var pulled = await OciImage.PullAsync(reference);
        using var file = File.Create(Path.Combine(dir, "web.img"));
        pulled.WriteTo(file);
        return 0;
    }
    case ["web-prepare", var dir]:
    {
        using var image = OciImage.Read(Path.Combine(dir, "web.img"));
        using var vm = new Machine(WebConfig(image));
        _ = vm.RunAsync();
        // In a session of its own, so that the restored machine's server is no program of this host's session.
        var entry = vm.EntrypointCommand();
        var r = await vm.ExecAsync(new GuestCommand("/bin/sh", ["-c", "setsid \"$@\" >/tmp/server.log 2>&1 </dev/null & exit 0", "sh", .. entry.Args]));
        if (r.ExitCode != 0) throw new InvalidOperationException($"the server did not start: {r.Stderr}");
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
            await vm.WaitForAsync("tcp", "127.0.0.1:80", timeout.Token);
        await Task.Delay(1000);
        var saved = await vm.SnapshotAsync();
        using var file = File.Create(Path.Combine(dir, "web.snap"));
        saved.WriteTo(file);
        return 0;
    }
    case ["web", var dir]:
    {
        // The image is read as the snapshot's machine had it (the file next to the snapshot).
        using var image = OciImage.Read(Path.Combine(dir, "web.img"));
        MachineSnapshot snapshot;
        using (var file = File.OpenRead(Path.Combine(dir, "web.snap")))
            snapshot = MachineSnapshot.Read(file);
        using var vm = Machine.Restore(snapshot, WebConfig(image));
        _ = vm.RunAsync();
        await using var published = vm.Publish(new IPEndPoint(IPAddress.Loopback, 0), "127.0.0.1:80");
        var endpoint = (IPEndPoint)published.LocalEndPoint;
        double first = await Get(endpoint);
        sw.Restart();
        await Get(endpoint);
        Console.WriteLine($"{first:F1} {sw.Elapsed.TotalMilliseconds:F1}");
        return 0;

        // A plain HTTP/1.0 GET over a socket (no HttpClient: its own start would be most of the time).
        async Task<double> Get(IPEndPoint to)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(to);
            await socket.SendAsync("GET / HTTP/1.0\r\nHost: localhost\r\n\r\n"u8.ToArray());
            var buffer = new byte[65536];
            int n = 0, got;
            while ((got = await socket.ReceiveAsync(buffer.AsMemory(n))) > 0 && n + got < buffer.Length) n += got;
            var head = System.Text.Encoding.ASCII.GetString(buffer, 0, Math.Min(n, 64));
            if (!head.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && !head.StartsWith("HTTP/1.0 200", StringComparison.Ordinal))
                throw new InvalidOperationException($"unexpected response: {head}");
            return sw.Elapsed.TotalMilliseconds;
        }
    }
    default:
        Console.Error.WriteLine("usage: embed | embed cpu interp|block | embed web-pull IMAGE DIR | embed web-prepare DIR | embed web DIR");
        return 2;
}

// As the Lambda Web Function sample's: 256 MiB, the block JIT, no outbound network.
static MachineConfig WebConfig(OciImage image) => new() { Image = image, MemoryBytes = 256UL << 20, Jit = GuestJit.BasicBlock };
