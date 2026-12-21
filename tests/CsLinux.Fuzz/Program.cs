using System.Diagnostics;
using System.Security.Cryptography;
using CsLinux.Fuzz;

// Fuzzes what cs-linux reads from outside the host process: image files, snapshot files and what
// the guest's kernel sends the host's devices (docs/fuzzing.md). Each target takes a byte string; the
// fuzzer mutates the target's seeds and runs it on each, on a thread of its own, and reports an
// input that crashes it (an exception that is no clean error), hangs it, or makes it allocate
// beyond the target's bound. A failing input is written to the output directory and reproduces
// with `replay`.
//
//   CsLinux.Fuzz run <target|all> [--seconds N] [--iterations N] [--seed N] [--out DIR]
//   CsLinux.Fuzz replay <target> <file>...
//   CsLinux.Fuzz seeds <target> <dir>
//   CsLinux.Fuzz list

var targets = Targets.All.ToDictionary(t => t.Name);
if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.Error.WriteLine("usage: CsLinux.Fuzz run <target|all> [--seconds N] [--iterations N] [--seed N] [--out DIR]");
    Console.Error.WriteLine("       CsLinux.Fuzz replay <target> <file>...");
    Console.Error.WriteLine("       CsLinux.Fuzz seeds <target> <dir>");
    Console.Error.WriteLine("       CsLinux.Fuzz list");
    return 2;
}

IEnumerable<ITarget> Pick(string name)
{
    if (name == "all") return Targets.All.Where(t => !t.Slow);
    if (!targets.TryGetValue(name, out var t)) throw new ArgumentException($"no target {name}; targets: {string.Join(", ", targets.Keys)}");
    return [t];
}

switch (args[0])
{
    case "list":
        foreach (var t in Targets.All) Console.WriteLine($"{t.Name,-12} {(t.Slow ? "(slow) " : "")}{t.Description}");
        return 0;
    case "seeds":
    {
        var t = Pick(args[1]).Single();
        Directory.CreateDirectory(args[2]);
        int i = 0;
        foreach (var s in t.Seeds()) File.WriteAllBytes(Path.Combine(args[2], $"{t.Name}-{i++}.bin"), s);
        return 0;
    }
    case "replay":
    {
        var t = Pick(args[1]).Single();
        int failed = 0;
        foreach (var path in args.Skip(2))
        {
            var r = Runner.RunOne(t, File.ReadAllBytes(path));
            Console.WriteLine($"{path}: {r.Kind}{(r.Detail is null ? "" : "\n" + r.Detail)}");
            if (r.Kind is not (Outcome.Ok or Outcome.CleanError)) failed = 1;
        }
        return failed;
    }
    case "run":
    {
        double seconds = 30;
        long iterations = long.MaxValue;
        ulong seed = (ulong)Environment.TickCount64 ^ (ulong)Environment.ProcessId << 32;
        string outDir = "fuzz-out";
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--seconds": seconds = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--iterations": iterations = long.Parse(args[++i]); break;
                case "--seed": seed = ulong.Parse(args[++i]); break;
                case "--out": outDir = args[++i]; break;
                default: throw new ArgumentException($"unknown option {args[i]}");
            }
        }
        var chosen = Pick(args[1]).ToList();
        int failures = 0;
        foreach (var t in chosen)
            failures += Runner.Fuzz(t, TimeSpan.FromSeconds(seconds / chosen.Count), iterations, seed, outDir);
        return failures == 0 ? 0 : 1;
    }
    default:
        Console.Error.WriteLine($"unknown command {args[0]}");
        return 2;
}

namespace CsLinux.Fuzz
{
    internal enum Outcome { Ok, CleanError, Crash, Hang, Allocation }

    internal readonly record struct Result(Outcome Kind, string? Detail, string Signature);

    /// <summary>A reader of input from outside: given any bytes, it must end with success or a clean error.</summary>
    internal interface ITarget
    {
        string Name { get; }
        string Description { get; }
        /// <summary>Whether a run takes long (a machine): left out of "all".</summary>
        bool Slow => false;
        /// <summary>How long one input may take.</summary>
        TimeSpan Timeout => TimeSpan.FromSeconds(10);
        /// <summary>How much an input may make the thread that runs it allocate.</summary>
        long MaxAllocated(byte[] input) => 256L << 20;
        IEnumerable<byte[]> Seeds();
        void Run(byte[] input);
        /// <summary>Whether e is a clean refusal of the input (a message for the user), not a bug.</summary>
        bool Clean(Exception e) => Targets.CleanByDefault(e);
    }

    internal static class Runner
    {
        public static Result RunOne(ITarget t, byte[] input)
        {
            Result result = new(Outcome.Ok, null, "");
            var thread = new Thread(() => result = RunHere(t, input), 64 << 20) { IsBackground = true, Name = "fuzz " + t.Name };
            thread.Start();
            if (!thread.Join(t.Timeout))
            {
                // The thread runs on; the process reports and leaves (a hang cannot be undone).
                return new Result(Outcome.Hang, $"no end within {t.Timeout.TotalSeconds}s", "hang");
            }
            return result;
        }

        private static Result RunHere(ITarget t, byte[] input)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Exception? error = null;
            try
            {
                t.Run(input);
            }
            catch (Exception e)
            {
                error = e;
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (error is not null && !Clean(t, error)) return new Result(Outcome.Crash, error.ToString(), Signature(error));
            if (allocated > t.MaxAllocated(input))
                return new Result(Outcome.Allocation, $"allocated {allocated >> 20} MiB for an input of {input.Length} bytes (bound {t.MaxAllocated(input) >> 20} MiB)", "alloc");
            return new Result(error is null ? Outcome.Ok : Outcome.CleanError, error?.Message, "");
        }

        private static bool Clean(ITarget t, Exception e)
        {
            // A clean error that wraps a bug is a bug.
            // (A parser's error wraps its own causes: those are the parser's.)
            for (var inner = e.InnerException; inner is not null && !Targets.IsParseError(inner); inner = inner.InnerException)
                if (Targets.IsBug(inner)) return false;
            return !Targets.IsBug(e) && t.Clean(e);
        }

        /// <summary>The exception's type and the first frame of cs-linux in it: one bug, however many inputs reach it.</summary>
        private static string Signature(Exception e)
        {
            var frame = new StackTrace(e, false).GetFrames().FirstOrDefault(f => f.GetMethod()?.DeclaringType?.Namespace?.StartsWith("CsLinux", StringComparison.Ordinal) == true);
            var m = frame?.GetMethod();
            return $"{e.GetType().Name} at {m?.DeclaringType?.Name}.{m?.Name}";
        }

        public static int Fuzz(ITarget t, TimeSpan time, long iterations, ulong seed, string outDir)
        {
            var corpus = t.Seeds().ToList();
            var rng = new Rng(seed ^ Stable(t.Name));
            var seen = new HashSet<string>();
            int failures = 0;
            long runs = 0, clean = 0;
            var sw = Stopwatch.StartNew();
            Console.WriteLine($"fuzz {t.Name}: seed {seed}, {corpus.Count} seeds, {time.TotalSeconds:0}s");
            // The seeds themselves first: each must be read without a bug.
            var queue = new Queue<byte[]>(corpus);
            while (runs < iterations && (queue.Count > 0 || sw.Elapsed < time))
            {
                byte[] input = queue.Count > 0 ? queue.Dequeue() : Mutator.Mutate(rng, corpus[rng.Below(corpus.Count)], corpus);
                var r = RunOne(t, input);
                runs++;
                if (r.Kind == Outcome.CleanError) clean++;
                if (r.Kind is Outcome.Ok or Outcome.CleanError) continue;
                if (!seen.Add(r.Signature)) continue;
                failures++;
                Directory.CreateDirectory(outDir);
                string path = Path.Combine(outDir, $"{t.Name}-{r.Kind.ToString().ToLowerInvariant()}-{Convert.ToHexStringLower(SHA256.HashData(input))[..12]}.bin");
                File.WriteAllBytes(path, input);
                Console.WriteLine($"FAIL {t.Name}: {r.Kind} {r.Signature}\n  input: {path}\n  replay: CsLinux.Fuzz replay {t.Name} {path}\n{Indent(r.Detail)}");
                // In CI the log is what is kept: the input itself, when it is small.
                if (input.Length <= 96 << 10) Console.WriteLine($"  input as base64 (echo ... | base64 -d > {Path.GetFileName(path)}):\n  {Convert.ToBase64String(input)}");
                if (r.Kind == Outcome.Hang) break;
            }
            Console.WriteLine($"fuzz {t.Name}: {runs} runs ({clean} refused cleanly) in {sw.Elapsed.TotalSeconds:0.0}s, {failures} failure(s)");
            return failures;
        }

        /// <summary>FNV-1a of the name: string.GetHashCode differs from process to process.</summary>
        private static ulong Stable(string s)
        {
            ulong h = 0xcbf29ce484222325;
            foreach (char c in s) h = (h ^ c) * 0x100000001b3;
            return h;
        }

        private static string Indent(string? s) => s is null ? "" : string.Join('\n', s.Split('\n').Take(30).Select(l => "    " + l));
    }

    /// <summary>xorshift64*: the same seed gives the same inputs.</summary>
    internal sealed class Rng(ulong seed)
    {
        private ulong _s = seed == 0 ? 0x9E3779B97F4A7C15 : seed;

        public ulong Next()
        {
            _s ^= _s >> 12;
            _s ^= _s << 25;
            _s ^= _s >> 27;
            return _s * 0x2545F4914F6CDD1D;
        }

        public int Below(int n) => n <= 0 ? 0 : (int)(Next() % (ulong)n);
        public bool Chance(int oneIn) => Below(oneIn) == 0;
    }
}
