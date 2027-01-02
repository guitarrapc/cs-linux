using System.Diagnostics;
using System.Text;
using Xunit;

namespace CsLinux.Tests;

/// <summary>What the host changes in a mounted directory reaches the guest's inotify, and what the guest changes does so once.</summary>
public sealed class HostEditsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cslinux-edits-").FullName;
    private readonly List<Machine> _machines = [];
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> s_told = new();

    static HostEditsTests() => HostEdits.Told = s_told.Enqueue;

    public void Dispose()
    {
        foreach (var vm in _machines) vm.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Deadline() => new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;
    private string P(string name) => Path.Combine(_root, name);

    private Machine Boot(bool readOnly = false, int cpus = 1)
    {
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromMinutes(2), Cpus = cpus };
        config.Mounts.Add(new Mount(_root, "/m", readOnly));
        var vm = new Machine(config);
        _machines.Add(vm);
        _ = vm.RunAsync();
        return vm;
    }

    private static async Task<string> Sh(Machine vm, string script)
    {
        GuestCommand Command(string text) => new("sh", "-c", text) { User = "root", Dir = "/" };
        ExecResult r;
        try
        {
            r = await vm.ExecAsync(Command(script), Deadline());
        }
        catch (OperationCanceledException)
        {
            // What the guest waits for, if it answers at all.
            string state;
            try { state = (await vm.ExecAsync(Command("cat /proc/loadavg; ps; for p in /proc/[0-9]*; do echo $p $(cat $p/wchan); done; ls -l /m | tail -40"), new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token)).Stdout; }
            catch (OperationCanceledException) { state = "it does not run another program either"; }
            Assert.Fail($"{script}: not done in time; the guest:\n{state}");
            throw;
        }
        Assert.True(r.ExitCode == 0, $"{script}: exit {r.ExitCode}: {r.Stderr}");
        return r.Stdout;
    }

    /// <summary>
    /// busybox's inotifyd: a line per event, its letter, the directory and the name. c: written to, e: attributes, w: closed after
    /// writing, m/y: moved from/to, n: made, d: removed, D: itself removed.
    /// </summary>
    private sealed class Watcher(GuestProcess process)
    {
        private readonly StringBuilder _text = new();
        private int _at;

        public static async Task<Watcher> Start(Machine vm, params string[] paths)
        {
            var p = await vm.StartProcessAsync(new GuestCommand("inotifyd", ["-", .. paths.Select(x => x + ":cewmyndD")]) { User = "root", Dir = "/" }, Deadline());
            var w = new Watcher(p);
            _ = w.Read();
            // It watches once a change of the guest's own is told.
            while (!w.Peek().Contains("\tprobe"))
            {
                await Sh(vm, "echo > /m/probe; rm -f /m/probe");
                await Task.Delay(50);
            }
            await Task.Delay(300);
            w.Take();
            return w;
        }

        private async Task Read()
        {
            var buf = new byte[4096];
            int n;
            while ((n = await process.Stdout.ReadAsync(buf)) > 0) lock (_text) _text.Append(Encoding.UTF8.GetString(buf, 0, n));
        }

        private string Peek() { lock (_text) return _text.ToString(); }

        private string Take()
        {
            lock (_text)
            {
                string s = _text.ToString(_at, _text.Length - _at);
                _at = _text.Length;
                return s.Replace("\t", " ");
            }
        }

        /// <summary>The events until one is told, and whatever comes in the half second after it.</summary>
        public async Task<string> Until(string line, int after = 500)
        {
            string all = "";
            // A busy host takes its time for many changes, and that is no failure: one that tells nothing for a minute is.
            for (Stopwatch t = Stopwatch.StartNew(), quiet = Stopwatch.StartNew(); quiet.Elapsed < TimeSpan.FromMinutes(1) && t.Elapsed < TimeSpan.FromMinutes(5); await Task.Delay(20))
            {
                string more = Take();
                if (more.Length > 0) quiet.Restart();
                all += more;
                if (("\n" + all).Contains("\n" + line + "\n"))
                {
                    await Task.Delay(after);
                    return (all + Take()).TrimEnd('\n').Replace('\n', '|');
                }
            }
            Assert.Fail($"no event '{line}', but:\n{all}\nrepeated:\n{string.Join('\n', s_told.TakeLast(30))}");
            return "";
        }

        public async Task<string> After(TimeSpan time)
        {
            await Task.Delay(time);
            return Take().TrimEnd('\n').Replace('\n', '|');
        }
    }

    /// <summary>Linux tells each change once. Elsewhere one can come in pieces: every event expected is there, whatever else is.</summary>
    private static void Told(string expected, string events)
    {
        if (OperatingSystem.IsLinux()) Assert.Equal(expected, events);
        else Assert.Empty(expected.Split('|').Except(events.Split('|')));
    }

    [Fact]
    public async Task TheGuestsWatchersAreToldOfTheHostsChanges()
    {
        Directory.CreateDirectory(P("dir"));
        File.WriteAllText(P("old"), "1");
        File.WriteAllText(P("dir/f"), "1");
        File.WriteAllText(P("save"), "1");
        var vm = Boot();
        var w = await Watcher.Start(vm, "/m", "/m/dir");
        await Sh(vm, "ls /m /m/dir");

        File.WriteAllText(P("new"), "hello");
        Told("n /m new|c /m new|w /m new", await w.Until("w /m new"));
        Assert.Equal("hello", await Sh(vm, "cat /m/new"));

        File.AppendAllText(P("old"), "2");
        Told("c /m old|w /m old", await w.Until("w /m old"));
        Assert.Equal("12", await Sh(vm, "cat /m/old"));

        // It grows by more pages than the guest has of it: the kernel's netfs must learn that the server has them.
        File.WriteAllText(P("old"), new string('x', 20000));
        await w.Until("w /m old");
        Assert.Equal("20000\n", await Sh(vm, "tr -d '\\0' < /m/old | wc -c"));
        File.WriteAllText(P("old"), "12");
        await w.Until("w /m old");

        File.WriteAllText(P("dir/f"), "123");
        Told("c /m/dir f|w /m/dir f", await w.Until("w /m/dir f"));

        File.Move(P("old"), P("dir/moved"));
        Told("m /m old|y /m/dir moved", await w.Until("y /m/dir moved"));
        Assert.Equal("12", await Sh(vm, "cat /m/dir/moved; test ! -e /m/old"));

        // An editor's save: a new file takes the old one's name.
        File.WriteAllText(P(".tmp"), "22");
        File.Move(P(".tmp"), P("save"), overwrite: true);
        string saved = await w.Until("y /m save");
        if (OperatingSystem.IsLinux()) Assert.Matches(@"^m /m \.host-[0-9a-f]+\|y /m save$", saved);
        Assert.Equal("22", await Sh(vm, "cat /m/save"));

        Directory.CreateDirectory(P("made"));
        Told("n /m made", await w.Until("n /m made"));
        File.Delete(P("new"));
        Told("d /m new", await w.Until("d /m new"));
        Directory.Delete(P("dir"), recursive: true);
        var gone = await w.Until("d /m dir");
        Assert.Contains("d /m/dir f", gone);
        Assert.Contains("d /m/dir moved", gone);
        Assert.Contains("D /m/dir", gone);
        Assert.Equal("made\nsave\n", await Sh(vm, "ls /m"));

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(P("save"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Told("e /m save", await w.Until("e /m save"));
            Assert.Equal("700\n", await Sh(vm, "stat -c %a /m/save"));
            File.CreateSymbolicLink(P("link"), "save");
            Told("n /m link", await w.Until("n /m link"));
            Assert.Equal("save\n", await Sh(vm, "readlink /m/link"));
        }
    }

    /// <summary>
    /// An editor writes a new file and moves it over the old one. The move can come while the new file is being told, which
    /// the guest's kernel then does not find: the old file's name is told as moved to all the same.
    /// </summary>
    [Fact]
    public async Task ASaveIsToldWhereverItsMoveComes()
    {
        File.WriteAllText(P("save"), "1");
        var vm = Boot();
        var w = await Watcher.Start(vm, "/m");
        for (int i = 0; i < 48; i++)
        {
            await Sh(vm, "cat /m/save");
            File.WriteAllText(P(".tmp"), "22");
            await Task.Delay(28 + i % 24);
            File.Move(P(".tmp"), P("save"), overwrite: true);
            await w.Until("y /m save", 50);
        }
        Assert.Equal("22", await Sh(vm, "cat /m/save; test ! -e /m/.tmp"));
    }

    [Fact]
    public async Task WhatTheHostRemovesMakesRoomForOtherOwners()
    {
        var vm = Boot();
        var w = await Watcher.Start(vm, "/m");
        await Sh(vm, "cd /m; mkdir d; touch f g h; chown 70 d f g h; ls -l");
        var owners = vm.HostFileOwners;
        int gone = owners.GoneCount; // the watcher's probes, which the guest removed
        Assert.Equal(4, owners.Count - gone);
        File.Delete(P("f"));
        Directory.Delete(P("d"));
        File.WriteAllText(P(".tmp"), "");
        File.Move(P(".tmp"), P("g"), overwrite: true);
        await w.Until("y /m g");
        for (var t = Stopwatch.StartNew(); owners.GoneCount < gone + 3 && t.Elapsed < TimeSpan.FromSeconds(20);) await Task.Delay(20);
        Assert.Equal((gone + 4, gone + 3), (owners.Count, owners.GoneCount));
        // One the host only moved is still the user's.
        File.Move(P("h"), P("i"));
        await w.Until("y /m i");
        Assert.Equal("70\n", await Sh(vm, "stat -c %u /m/i"));
        Assert.Equal(gone + 3, owners.GoneCount);
    }

    [Fact]
    public async Task TheGuestsOwnChangesAreToldOnce()
    {
        var vm = Boot();
        var w = await Watcher.Start(vm, "/m");
        await Sh(vm, "cd /m; echo a > f; echo b >> f; chmod 600 f; mkdir d; mv f g; ln -s g l; ln g h; rm h; exec 3> long; echo 1 >&3; sleep 0.3; echo 2 >&3; exec 3>&-; rmdir d");
        string own = await w.After(TimeSpan.FromSeconds(1));
        Assert.Equal("n /m f|c /m f|w /m f|c /m f|w /m f|e /m f|n /m d|m /m f|y /m g|n /m l|n /m h|d /m h|n /m long|c /m long|c /m long|w /m long|d /m d", own);
        // The host's change of a file the guest made is the host's.
        File.AppendAllText(P("g"), "c");
        Told("c /m g|w /m g", await w.Until("w /m g"));
    }

    [Fact]
    public async Task NothingRunsInTheGuestForItsOwnChanges()
    {
        var vm = Boot(cpus: 2);
        await Sh(vm, """
            cd /m; mkdir n; cp -r /etc n/; mv n m; tar cf t.tar m; mkdir x; tar xf t.tar -C x; find x -exec touch {} +; chmod -R go-w x
            """);
        // A command at a time: a slow host (a busy Windows runner) takes minutes for all of it.
        for (int round = 0; round < 5; round++)
            await Sh(vm, """
                cd /m
                for i in 1 2 3 4; do
                  (j=0; while [ $j -lt 8 ]; do echo a > p$i; mv p$i q$i; echo b >> q$i; ln q$i r$i; rm q$i r$i; mkdir -p s$i/t; rm -r s$i; j=$((j+1)); done) &
                done
                wait
                """);
        await Sh(vm, "rm -rf /m/m; sleep 0.5");
        await Sh(vm, "test ! -e /usr/lib/cs-linux/repeat");
        // The host's own change starts it.
        File.WriteAllText(P("t.tar"), "");
        await Sh(vm, "while [ ! -e /usr/lib/cs-linux/repeat ]; do sleep 0.05; done");
    }

    [Fact]
    public async Task AReadOnlyMountTellsToo()
    {
        File.WriteAllText(P("f"), "1");
        var vm = Boot(readOnly: true);
        var p = await vm.StartProcessAsync(new GuestCommand("inotifyd", "-", "/m:cwn") { User = "root", Dir = "/" }, Deadline());
        await Sh(vm, "while ! ls -l /proc/[0-9]*/fd 2>/dev/null | grep -q inotify; do sleep 0.05; done; sleep 0.2");
        File.WriteAllText(P("f"), "23");
        var buf = new byte[256];
        int n = 0;
        while (!Encoding.UTF8.GetString(buf, 0, n).Contains("w\t/m\tf")) n += await p.Stdout.ReadAsync(buf.AsMemory(n), Deadline());
        Assert.Equal("23", await Sh(vm, "cat /m/f"));
        await Sh(vm, "! touch /m/x 2>/dev/null && ! echo > /m/f 2>/dev/null");
        await p.DisposeAsync();
    }

    [Fact]
    public async Task AProgramThatHasAFileOpenReadsWhatTheHostAdds()
    {
        File.WriteAllText(P("log"), "one\n");
        var vm = Boot();
        // Reads to the end, waits for an event, and reads on from there: what tail -f does. macOS may first tell
        // of the file's making, which was before the machine's boot.
        await Sh(vm, "mkdir -p /t; printf '#!/bin/sh\\necho \"$1\" >> /t/ev\\n' > /t/h; chmod +x /t/h");
        await Sh(vm, "(inotifyd /t/h /m/log:c >/dev/null 2>&1 &) ; while ! ls -l /proc/[0-9]*/fd 2>/dev/null | grep -q inotify; do sleep 0.05; done; sleep 0.2");
        var reader = vm.ExecAsync(new GuestCommand("sh", "-c", "exec < /m/log; cat > /t/out; echo ready > /t/ready; until grep -q two /t/out; do while [ ! -s /t/ev ]; do sleep 0.01; done; : > /t/ev; cat >> /t/out; done; cat /t/out") { User = "root", Dir = "/" }, Deadline());
        await Sh(vm, "while [ ! -s /t/ready ]; do sleep 0.01; done");
        File.AppendAllText(P("log"), "two\n");
        Assert.Equal("one\ntwo\n", (await reader).Stdout);
    }

    [Fact]
    public async Task ARestoredMachineIsToldOnItsOwnMounts()
    {
        File.WriteAllText(P("f"), "1");
        var vm = Boot();
        var w = await Watcher.Start(vm, "/m");
        File.WriteAllText(P("f"), "22");
        await w.Until("w /m f");
        // The program that repeats the changes is in the snapshot, with a connection that is gone.
        var snapshot = await vm.SnapshotAsync(Deadline());
        vm.Dispose();
        var config = new MachineConfig { ExecTimeout = TimeSpan.FromMinutes(2) };
        config.Mounts.Add(new Mount(_root, "/m"));
        var again = Machine.Restore(snapshot, config);
        _machines.Add(again);
        _ = again.RunAsync();
        Assert.Equal("22", await Sh(again, "cat /m/f"));
        w = await Watcher.Start(again, "/m");
        File.WriteAllText(P("f"), "333");
        await w.Until("w /m f");
        Assert.Equal("333", await Sh(again, "cat /m/f"));
    }

    [Fact]
    public async Task ManyChangesAreAllTold()
    {
        var vm = Boot(cpus: 2);
        var w = await Watcher.Start(vm, "/m");
        for (int i = 0; i < 300; i++) File.WriteAllText(P($"f{i}"), "x");
        var made = await w.Until("w /m f299");
        for (int i = 0; i < 300; i++) Assert.Contains($"n /m f{i}|", made);
        for (int i = 0; i < 300; i++) File.Delete(P($"f{i}"));
        // On a busy host each takes a while; none is left out.
        string gone = "";
        for (Stopwatch t = Stopwatch.StartNew(), quiet = Stopwatch.StartNew(); quiet.Elapsed < TimeSpan.FromMinutes(1) && t.Elapsed < TimeSpan.FromMinutes(5) && gone.Split('|').Count(l => l.StartsWith('d')) < 300;)
        {
            string more = await w.After(TimeSpan.FromMilliseconds(100));
            if (more.Length > 0) quiet.Restart();
            gone += "|" + more;
        }
        for (int i = 0; i < 300; i++) Assert.Contains($"d /m f{i}|", gone + "|");
    }

    /// <summary>
    /// macOS tells all that happened to a file of late at once, "changed" before "made" (.NET's FileSystemWatcher
    /// makes two events of it): what is there says what it was.
    /// </summary>
    [Fact]
    public void ChangesToldOutOfOrderAreFoundByWhatIsThere()
    {
        const HostChange first = HostChange.Content | HostChange.Attributes, all = first | HostChange.Appeared;
        var fs = new HostDirFs(_root);
        using var share = new ShareWatch(fs, _ => Task.CompletedTask, inOrder: false);
        string Found(string name, HostChange also = HostChange.None)
            => string.Join('|', share.Find([new("/" + name, (first, all | also))]).Select(r => $"{(char)r.Kind} {r.Path}"));

        File.WriteAllText(P("f"), "1");
        File.WriteAllText(P("listed"), "1");
        share.Listed("/", [.. fs.ReadDir("/").Where(e => e.Name == "listed")]);
        // New to the guest, then changed; one it knows is changed, though it is told as made too.
        Assert.Equal("c /f", Found("f"));
        File.AppendAllText(P("f"), "2");
        Assert.Equal("w /f", Found("f"));
        Assert.Equal("", Found("f"));
        File.AppendAllText(P("listed"), "2");
        Assert.Equal("w /listed", Found("listed"));
        // An editor's save, and removals.
        File.WriteAllText(P(".tmp"), "333");
        File.Move(P(".tmp"), P("f"), overwrite: true);
        Assert.Equal("v /f", Found("f"));
        File.Delete(P("f"));
        Assert.Equal("u /f", Found("f", HostChange.Vanished));
        Assert.Equal("", Found("came-and-went", HostChange.Vanished));
    }

    /// <summary>Any host drops changes when there are too many.</summary>
    [Fact]
    public void ChangesNotToldAreFoundByWhatIsThere()
    {
        var fs = new HostDirFs(_root);
        string Found(ShareWatch share, params (string Path, HostChange Change)[] told)
        {
            var batch = told.Select(t => KeyValuePair.Create(t.Path, (t.Change, t.Change))).ToList();
            return string.Join('|', share.Find([.. batch, .. share.Untold(batch)]).Select(r => $"{(char)r.Kind} {r.Path}").Order());
        }

        Directory.CreateDirectory(P("d"));
        foreach (var n in (string[])["save", "same", "listed", "d/f"]) File.WriteAllText(P(n), "1");
        using var mac = new ShareWatch(fs, _ => Task.CompletedTask, inOrder: false);
        using var other = new ShareWatch(fs, _ => Task.CompletedTask, inOrder: true);
        foreach (var share in (ShareWatch[])[mac, other])
        {
            share.Listed("/", fs.ReadDir("/"));
            foreach (var n in (string[])["/", "/save", "/same", "/d", "/d/f"]) share.Seen(n, fs.Stat(n));
        }
        // An editor's save, of which only the name it leaves is told.
        File.WriteAllText(P(".tmp"), "22");
        File.Move(P(".tmp"), P("save"), overwrite: true);
        File.Delete(P("d/f"));
        File.AppendAllText(P("same"), "2");
        File.Delete(P("listed"));
        foreach (var share in (ShareWatch[])[mac, other])
        {
            Assert.Equal("u /.tmp|u /d/f|u /listed|v /save|w /same", Found(share, ("/.tmp", HostChange.Vanished)));
            Assert.Equal("", Found(share));
        }
        // The guest's own changes are known.
        File.WriteAllText(P("own"), "1");
        other.Own("/own", fs.Stat("/own"));
        Assert.Equal("", Found(other));
        // But not the host's that gave its name to another file while the guest went on with the one it had open.
        var open = new P9Server.Fid("/own", P9FileType.File, 0, fs.Stat("/own").Id, new P9Volume(), new P9Volume());
        if (!open.FileId.IsKnown) return;
        other.OwnNow(open.Path, open.FileId);
        Assert.Equal("", Found(other));
        other.OwnWrite(open);
        File.WriteAllText(P(".tmp"), "22");
        File.Move(P(".tmp"), P("own"), overwrite: true);
        other.OwnNow(open.Path, open.FileId);
        other.OwnWritten(open);
        Assert.Equal("v /own", Found(other));
    }
}
