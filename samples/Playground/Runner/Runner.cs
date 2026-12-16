using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

// The guest's resident runner. The host starts it once, it warms itself up by running a sample
// program, says it is ready, and waits on a FIFO. The host then snapshots the machine, and every
// request restores that snapshot: the restored runner gets the request, runs the assembly the host
// compiled, with its standard output and error on two more FIFOs, writes the exit code and exits.
// One machine runs one request, so nothing a program does stays for the next one.
//
// With --prepare, the runner does not run the program: it has the JIT compile each of the
// program's methods (RuntimeHelpers.PrepareMethod), and the runtime, started with
// DOTNET_JitDisasm, lists the machine code on the standard output.
//
// Usage: dotnet runner.dll <dir> <warm-up.dll> [--prepare]  (the host compiles this file at startup)
//   <dir>/req     FIFO: a line naming the assembly to run
//   <dir>/out     FIFO: the program's standard output
//   <dir>/err     FIFO: the program's standard error
//   <dir>/status  the exit code, written before the runner exits
//   <dir>/ready   made once the runner waits for its request

static class Runner
{
    [DllImport("libc", SetLastError = true)]
    private static extern int dup2(int oldfd, int newfd);

    private static int Main(string[] args)
    {
        string dir = args[0];
        bool prepare = args.Contains("--prepare");

        // Warm up what every program uses: the loader, reflection on the entry point, the console,
        // string formatting, LINQ, collections. Its output goes where the runner's does (/dev/null).
        if (args.Length > 1) { if (prepare) Prepare(File.ReadAllBytes(args[1])); else Run(File.ReadAllBytes(args[1]), []); }

        File.WriteAllText(Path.Combine(dir, "ready"), "");
        string request = File.ReadAllText(Path.Combine(dir, "req")).Trim();
        string[] parts = request.Split('\n');
        byte[] image = File.ReadAllBytes(parts[0]);

        // The host's client opens both ends for reading; these opens wait for it.
        using var stdout = File.OpenHandle(Path.Combine(dir, "out"), FileMode.Open, FileAccess.Write);
        using var stderr = File.OpenHandle(Path.Combine(dir, "err"), FileMode.Open, FileAccess.Write);
        dup2((int)stdout.DangerousGetHandle(), 1);
        dup2((int)stderr.DangerousGetHandle(), 2);
        // The exit code, also when the program calls Environment.Exit.
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Console.Out.Flush();
            Console.Error.Flush();
            File.WriteAllText(Path.Combine(dir, "status"), Environment.ExitCode.ToString());
        };
        Environment.ExitCode = prepare ? Prepare(image) : Run(image, parts.Skip(1).ToArray());
        return Environment.ExitCode;
    }

    private static int Prepare(byte[] image)
    {
        try
        {
            var assembly = new AssemblyLoadContext("program").LoadFromStream(new MemoryStream(image));
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = [.. e.Types.OfType<Type>()]; }
            const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            foreach (var type in types)
            {
                if (type.ContainsGenericParameters) continue; // open generic types have no code of their own
                foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
                {
                    if (method.IsAbstract || method.ContainsGenericParameters) continue;
                    try { System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle); }
                    catch (Exception e) { Console.Error.WriteLine($"{type.FullName}.{method.Name}: {e.Message}"); }
                }
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    private static int Run(byte[] image, string[] args)
    {
        try
        {
            var context = new AssemblyLoadContext("program");
            var assembly = context.LoadFromStream(new MemoryStream(image));
            var entry = assembly.EntryPoint ?? throw new InvalidOperationException("the program has no entry point (static void Main)");
            object?[]? arguments = entry.GetParameters().Length == 0 ? null : [args];
            object? result = entry.Invoke(null, arguments);
            return result is int code ? code : Environment.ExitCode;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            Console.Out.Flush();
            // As the runtime reports it, without the runner's reflection frames under Main.
            var lines = e.InnerException.ToString().Split('\n')
                .Where(l => !l.TrimStart().StartsWith("at System.Reflection.", StringComparison.Ordinal));
            Console.Error.WriteLine("Unhandled exception. " + string.Join('\n', lines));
            return 134; // what the runtime exits with on an unhandled exception (SIGABRT)
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}
