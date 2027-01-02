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

    /// <summary>Appends as a program that lets others write the file meanwhile: File.AppendAllText does not, on Windows.</summary>
    private void Append(string name, string text)
    {
        using var f = new FileStream(P(name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        f.Write(Encoding.UTF8.GetBytes(text));
    }

    private string Read(string name)
    {
        using var f = new StreamReader(new FileStream(P(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return f.ReadToEnd();
    }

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
    public async Task TheHostsChangesOfAFileTheGuestWritesToAreTold()
    {
        File.WriteAllText(P("log"), "");
        var vm = Boot();
        var w = await Watcher.Start(vm, "/m");
        // A shell that keeps the file open, and writes when told to.
        await Sh(vm, "mkfifo /tmp/in; (exec 3>>/m/log; while read x; do echo $x >&3; done < /tmp/in) >/dev/null 2>&1 & exec 4>/tmp/in; echo abc >&4; sleep 300 >/dev/null 2>&1 & until grep -q abc /m/log; do sleep 0.05; done");
        Assert.Equal("c /m log", await w.Until("c /m log"));
        Append("log", "host\n");
        Told("c /m log|w /m log", await w.Until("w /m log"));
        Assert.Equal("abc\nhost\n", await Sh(vm, "cat /m/log"));
        await Sh(vm, "echo def > /tmp/in; until grep -q def /m/log; do sleep 0.05; done");
        Assert.Equal("c /m log", await w.After(TimeSpan.FromSeconds(1)));
        Assert.Equal("abc\nhost\ndef\n", Read("log"));
        // Without a change of its size.
        using (var f = File.Open(P("log"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) f.Write("xyz"u8);
        Told("c /m log|w /m log", await w.Until("w /m log"));
        Assert.Equal("xyz\nhost\ndef\n", await Sh(vm, "cat /m/log"));
        await Sh(vm, "pkill sleep; usleep 300000");
        Assert.Equal("w /m log", await w.After(TimeSpan.FromSeconds(1)));
    }

    /// <summary>
    /// The answer to one program's look at a file can reach its kernel after another's write, and is older: it must not
    /// make the file shorter again, or the next append goes over the last one.
    /// </summary>
    [Theory]
    [InlineData("root")]
    [InlineData("web")]
    public async Task NoAppendIsLostWhileAnotherProgramLooksAtTheFile(string user)
    {
        File.WriteAllText(P("log"), "");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(P("log"), (UnixFileMode)0x1B6);
        var vm = Boot(cpus: 2);
        await Sh(vm, $"echo 'web:x:70:70::/:/bin/sh' >> /etc/passwd; chown {user} /m/log");
        // A look that began before the file was open can still do it: the writer has it open first.
        await Sh(vm, "(exec 3>>/m/log; echo > /tmp/open; until [ -e /tmp/go ]; do sleep 0.1; done; i=0; while [ $i -lt 2000 ]; do echo line-$((i%1000)) >&3; i=$((i+1)); done; echo > /tmp/done) >/dev/null 2>&1 & until [ -e /tmp/open ]; do sleep 0.1; done");
        var other = await vm.StartProcessAsync(new GuestCommand("sh", "-c", "while :; do chmod 666 /m/log; ls -l /m/log; done >/dev/null") { User = user, Dir = "/" }, Deadline());
        await Sh(vm, "sleep 0.2; echo > /tmp/go; until [ -e /tmp/done ]; do sleep 0.1; done");
        await other.DisposeAsync();
        string all = string.Concat(Enumerable.Repeat(string.Concat(Enumerable.Range(0, 1000).Select(i => $"line-{i}\n")), 2));
        // What the host has: a read of the guest's during a write can find zeros, which is a bug of its kernel's (netfs).
        Assert.Equal(all, Read("log"));
        Assert.Equal($"{all.Length}\n", await Sh(vm, "stat -c %s /m/log"));
        // What the kernel has of a file open by two names, of one removed and made again, and of one that shrank.
        await Sh(vm, """
            is() { [ "$2" = "$3" ] || { echo "$1: $2, not $3" >&2; exit 1; }; }
            cd /m; echo 12345 > a; exec 3>>a
            ln a b; is linked "$(cat b)" 12345
            echo 6 >&3; sleep 1.2; is written "$(wc -c < b)" 8
            echo 7 >> b; sleep 1.2; is other "$(wc -c < a)" 10
            rm a; ln b a; is again "$(wc -c < a)" 10
            echo 8 >&3; sleep 1.2; is both "$(wc -c < a) $(stat -c %s b)" "12 12"
            : > a; is emptied "$(stat -c %s a)" 0
            sleep 1.2; is emptied-too "$(stat -c %s b)" 0
            echo 9 >&3; sleep 1.2; is after "$(stat -c %s a b | tr '\n' ' ')" "2 2 "
            mv a c; mv b a; rm c; sleep 1.2; is moved "$(stat -c %s a)" 2
            """);
        Assert.Equal("9\n", Read("a"));
    }

    /// <summary>The guest's kernel has one fid for all names of a file that is open: one by a name that is gone stands for those left.</summary>
    [Fact]
    public async Task AFileOpenByANameThatIsGoneIsThereByItsOthers()
    {
        var vm = Boot();
        Assert.Equal("1 1 2 2 new 2 ", await Sh(vm, """
            cd /m; mkdir d; echo 1 > a; exec 3>>a
            (ln a d/b; rm a; cat d/b; ln d/b c; cat c; echo 2 > c; cat d/b
            echo new > a; mv d e; cat e/b; : > c; echo 3 > e/b; cat a; rm e/b; stat -c %s c) 2>&1 | tr '\n' ' '
            """));
        Assert.Equal(("3\n", "new\n"), (Read("c"), Read("a")));
    }

    /// <summary>However many names came and went, and whatever is in their place: what is opened is the file, or nothing.</summary>
    [Fact]
    public async Task AnotherFileIsNeverOpenedInPlaceOfOneWhoseNameIsGone()
    {
        var vm = Boot();
        await Sh(vm, """
            cd /m; echo original > a; exec 3>>a; ln a b
            i=0; while [ $i -lt 24 ]; do ln a tmp$i; rm tmp$i; i=$((i+1)); done
            rm a; echo new > a; echo update > b
            """);
        Assert.Equal(("new\n", "update\n"), (Read("a"), Read("b")));
        // A directory of a name that is gone is a file now.
        Assert.Equal("original\n", await Sh(vm, "cd /m; echo original > e; exec 3>>e; mkdir d; ln e d/x; ln e f; rm d/x; rmdir d; echo file > d; rm e; cat f"));
        // No name is left, or the one there was is another file's: by a removal, and by a rename.
        string gone = await Sh(vm, """
            cd /m; echo old > g; exec 3>>g; rm g; echo new > g
            (echo bad > /proc/self/fd/3) 2>/dev/null; cat g
            echo old > h; exec 4>>h; echo new > i; mv i h
            (echo bad > /proc/self/fd/4) 2>/dev/null; (ln -L /proc/self/fd/4 j && cat j) 2>/dev/null; cat h
            """);
        Assert.Equal("new\nnew\n", gone);
        Assert.Equal(("new\n", "new\n"), (Read("g"), Read("h")));
    }

    /// <summary>The guest appends to a file while the host writes to the start of it: both see what is there in the end.</summary>
    [Fact]
    public async Task TheGuestReadsWhatIsThereAfterBothWrote()
    {
        File.WriteAllText(P("log"), new string('.', 64));
        var vm = Boot(cpus: 2);
        var w = await Watcher.Start(vm, "/m");
        var writer = Sh(vm, "exec 3>>/m/log; i=0; while [ $i -lt 3000 ]; do echo line-$i >&3; i=$((i+1)); done; exec 3>&-");
        using (var f = File.Open(P("log"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            for (int i = 0; !writer.IsCompleted; i++)
            {
                f.Position = i % 64;
                f.WriteByte((byte)('a' + i % 26));
                f.Flush();
                await Task.Delay(5);
            }
        }
        await writer;
        await w.Until("w /m log");
        string there = Read("log");
        Assert.Equal(64 + Enumerable.Range(0, 3000).Sum(i => $"line-{i}\n".Length), there.Length);
        Assert.Equal(there, await Sh(vm, "cat /m/log"));
    }

    /// <summary>What the host changes is told whatever the guest does to the file before it is looked at, and the guest's own is not.</summary>
    [Fact]
    public void AnOpenFilesChangesAreKnownForWhoseTheyAre()
    {
        var fs = new HostDirFs(_root);
        const HostChange content = HostChange.Content;
        string[] names = ["open", "closed", "moved", "mode", "late", "first"];
        foreach (var n in names) File.WriteAllText(P(n), "0");
        using var share = new ShareWatch(fs, _ => Task.CompletedTask);
        foreach (var n in names) share.Seen("/" + n, fs.Stat("/" + n));
        string Found(string name, HostChange told = content)
            => string.Join('|', share.Find([new("/" + name, (told, told))]).Select(r => $"{(char)r.Kind} {r.Path}"));
        P9Server.Fid Open(string name)
        {
            var file = fs.Open("/" + name, new P9OpenFlags(Read: true, Write: true, Truncate: false, Append: false));
            return new("/" + name, P9FileType.File, 0, P9Server.FileKey.Of(file.Stat()), new P9Volume(), new P9Volume()) { File = file };
        }
        void Write(P9Server.Fid f, string text, Action? meanwhile = null)
        {
            ulong at = f.File!.Stat().Size;
            share.Writes(f);
            f.File.WriteAt(Encoding.UTF8.GetBytes(text), (long)at);
            meanwhile?.Invoke();
            share.Wrote(f, at + (ulong)text.Length);
        }
        void Close(P9Server.Fid f)
        {
            var file = f.File!;
            f.File = null;
            share.Closing(f, file);
            file.Dispose();
            share.Closed(f);
        }
        void Host(string name) => Append(name, "host");

        // While it is open: only the host's, each once, whatever the guest wrote before and after.
        var f = Open("open");
        Write(f, "1");
        Assert.Equal("", Found("open"));
        Host("open");
        Assert.Equal("w /open", Found("open"));
        Assert.Equal("", Found("open"));
        Write(f, "2");
        Assert.Equal("", Found("open"));
        Host("open");
        Write(f, "3");
        Assert.Equal("w /open", Found("open"));
        Assert.Equal("", Found("open"));
        Write(f, "4", meanwhile: () => Host("open"));
        Assert.Equal("w /open", Found("open"));
        // A write is being done: whose the change is shows after it.
        Write(f, "5", meanwhile: () => Assert.Equal("", Found("open")));
        Assert.Equal("", Found("open"));
        // Another fid of the same file writes too.
        var g = Open("open");
        Write(g, "6");
        Write(f, "7");
        Close(g);
        Assert.Equal("", Found("open"));
        Host("open");
        Close(f);
        Assert.Equal("w /open", Found("open"));
        Assert.Equal("", Found("open"));

        // The host's comes before the guest's close, its rename, its chmod and its first write.
        f = Open("closed");
        Write(f, "1");
        Host("closed");
        Close(f);
        Assert.Equal("w /closed", Found("closed"));
        Host("moved");
        share.Before("/moved");
        fs.Rename("/moved", "/to");
        share.OwnMove("/moved", "/to");
        Assert.Equal("", Found("moved"));
        Assert.Equal("w /to", Found("to", HostChange.Appeared));
        Assert.Equal("", Found("to"));
        Host("mode");
        share.Before("/mode");
        fs.SetAttr("/mode", new P9SetAttr { Mode = 0x100 });
        share.OwnNow("/mode");
        Assert.Equal("w /mode", Found("mode", HostChange.Content | HostChange.Attributes));
        Assert.Equal("", Found("mode", HostChange.Content | HostChange.Attributes));
        Host("first");
        f = Open("first");
        Write(f, "1");
        Assert.Equal("w /first", Found("first"));
        Close(f);
        Assert.Equal("", Found("first"));

        // Hosts that set a file's times late do so by themselves.
        f = Open("late");
        for (int i = 0; i < 5; i++)
        {
            Write(f, "1");
            Thread.Sleep(300);
            Assert.Equal("", Found("late"));
        }
        Close(f);
        Assert.Equal("", Found("late"));
        if (!OperatingSystem.IsWindows()) return;
        File.SetAttributes(P("mode"), FileAttributes.Normal); // for the directory's removal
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

    /// <summary>The directories the guest came by stay watched by the names a move on the host gives them, and by no others.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADirectoryTheHostMovesIsStillWatched(bool tree)
    {
        if (!tree && !OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(P("old/in"));
        Directory.CreateDirectory(P("other"));
        var fs = new HostDirFs(_root);
        var told = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Changed(string directory, string name, HostChange change) => told.Enqueue(P9Server.Join(directory, name));
        using HostWatcher w = tree ? new TreeWatcher(fs) { Changed = Changed, Dropped = () => { } } : new InotifyWatcher(fs) { Changed = Changed, Dropped = () => { } };
        foreach (var d in (string[])["/", "/old", "/old/in", "/other"]) w.Watch(d);
        async Task Told(string name)
        {
            File.WriteAllText(P(name), "1");
            for (var t = Stopwatch.StartNew(); !told.Contains("/" + name); await Task.Delay(10))
                Assert.True(t.Elapsed < TimeSpan.FromSeconds(20), $"{name} not told, but {string.Join(' ', told)}");
        }
        await Told("old/in/a");
        // In its directory, to another one, and back in the place of one that is gone.
        Directory.Move(P("old"), P("new"));
        await Told("new/b");
        await Told("new/in/c");
        Directory.Move(P("new"), P("other/new"));
        await Told("other/new/d");
        await Told("other/new/in/e");
        Directory.CreateDirectory(P("old"));
        Directory.Delete(P("old"));
        Directory.Move(P("other/new"), P("old"));
        await Told("old/in/f");
        // A new directory by a name one had is another one, which the guest did not come by.
        Directory.CreateDirectory(P("new/in"));
        File.WriteAllText(P("new/in/g"), "1");
        await Told("h");
        Assert.DoesNotContain("/new/in/g", told);
    }

    [Fact]
    public async Task TheGuestIsToldOfWhatIsInADirectoryTheHostMoved()
    {
        Directory.CreateDirectory(P("old/in"));
        Directory.CreateDirectory(P("other"));
        File.WriteAllText(P("old/in/f"), "1");
        var vm = Boot();
        var w = await Watcher.Start(vm, "/m", "/m/old", "/m/old/in");
        await Sh(vm, "cat /m/old/in/f; ls /m/other");
        // busybox names a watch by the path it was asked for.
        Directory.Move(P("old"), P("new"));
        await w.Until("y /m new");
        File.AppendAllText(P("new/in/f"), "2");
        await w.Until("w /m/old/in f");
        Directory.Move(P("new"), P("other/new"));
        await Sh(vm, "until [ -e /m/other/new/in/f ] && [ ! -e /m/new ]; do sleep 0.1; done");
        await w.After(TimeSpan.FromSeconds(1));
        File.AppendAllText(P("other/new/in/f"), "3");
        await w.Until("w /m/old/in f");
        Assert.Equal("123", await Sh(vm, "cat /m/other/new/in/f"));
    }

    /// <summary>The guest's kernel knows a file under another name by its number, which a listing has too.</summary>
    [Fact]
    public void AFilesNumberIsTheSameByAnyName()
    {
        Directory.CreateDirectory(P("d"));
        File.WriteAllText(P("d/f"), "1");
        var fs = new HostDirFs(_root);
        ulong Listed(string directory, string name) => fs.ReadDir(directory).Single(e => e.Name == name) is var e ? P9Server.Inode(P9Server.Join(directory, name), e.Ino, e.Dev) : 0;
        ulong Number(string path) => fs.Stat(path) is var a ? P9Server.Inode(path, a.Ino, a.Dev) : 0;
        var (d, f) = (Number("/d"), Number("/d/f"));
        Assert.NotEqual(d, f);
        Assert.Equal((d, f), (Listed("/", "d"), Listed("/d", "f")));
        using (var open = fs.Open("/d/f", new P9OpenFlags(Read: true, Write: false, Truncate: false, Append: false)))
            Assert.Equal(f, open.Stat() is var a ? P9Server.Inode("/d/f", a.Ino, a.Dev) : 0);
        Directory.Move(P("d"), P("e"));
        Assert.Equal((d, f), (Number("/e"), Number("/e/f")));
        Assert.Equal((d, f), (Listed("/", "e"), Listed("/e", "f")));
    }

    /// <summary>A watcher that has no watch, as when the host's user is at the limit, leaves no thread and no descriptor.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AWatcherThatEndsLeavesNothing(int watches)
    {
        if (!OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(P("a"));
        Directory.CreateDirectory(P("b"));
        int left = watches;
        var w = new InotifyWatcher(new HostDirFs(_root)) { Changed = (_, _, _) => { }, Dropped = () => { }, Added = wd => left-- > 0 ? wd : -28 };
        foreach (var d in (string[])["/", "/a", "/b"]) w.Watch(d);
        Assert.Equal((watches, watches == 0), (w.Count, w.IsIdle));
        // The last watch goes as well.
        if (watches == 2) foreach (var d in (string[])["/", "/a"]) w.Forget(d);
        w.Dispose();
        Assert.True(SpinWait.SpinUntil(() => w.IsIdle, TimeSpan.FromSeconds(10)));
        w.Watch("/b");
        Assert.True(w.IsIdle);
    }

    [Fact]
    public async Task ManyChangesAreAllTold()
    {
        var vm = Boot(cpus: 2);
        var w = await Watcher.Start(vm, "/m");
        for (int i = 0; i < 300; i++) File.WriteAllText(P($"f{i}"), "x");
        var made = await w.Until("w /m f299");
        // macOS tells them in its own order.
        for (var t = Stopwatch.StartNew(); made.Split('|').Count(l => l.StartsWith("w ")) < 300 && t.Elapsed < TimeSpan.FromMinutes(1);) made += "|" + await w.After(TimeSpan.FromMilliseconds(100));
        string[] lines = made.Split('|');
        for (int i = 0; i < 300; i++) Assert.True(lines.Contains($"n /m f{i}"), $"f{i}: {string.Join('|', lines.Where(l => l.EndsWith($" f{i}")))}");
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
            => Of(name, all | also);
        string Of(string name, HostChange told)
            => string.Join('|', share.Find([new("/" + name, (first, told))]).Select(r => $"{(char)r.Kind} {r.Path}"));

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
        // What is told of a new file can be told in two parts: the first waits once.
        File.WriteAllText(P("parts"), "1");
        Assert.Equal("", Of("parts", first));
        Assert.Equal("c /parts", Of("parts", all));
        File.WriteAllText(P("unseen"), "1");
        Assert.Equal("", Of("unseen", first));
        Assert.Equal("w /unseen", Of("unseen", first));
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
        var open = new P9Server.Fid("/own", P9FileType.File, 0, P9Server.FileKey.Of(fs.Stat("/own")), new P9Volume(), new P9Volume());
        if (!open.FileId.IsKnown || OperatingSystem.IsWindows()) return; // which lets no file take the name of an open one
        other.OwnNow(open.Path, open.FileId);
        Assert.Equal("", Found(other));
        open.File = fs.Open("/own", new P9OpenFlags(Read: true, Write: true, Truncate: false, Append: false));
        other.Writes(open);
        other.Wrote(open, 0);
        File.WriteAllText(P(".tmp"), "22");
        File.Move(P(".tmp"), P("own"), overwrite: true);
        other.OwnNow(open.Path, open.FileId);
        other.Closing(open, open.File);
        open.File.Dispose();
        other.Closed(open);
        Assert.Equal("v /own", Found(other));
    }
}
