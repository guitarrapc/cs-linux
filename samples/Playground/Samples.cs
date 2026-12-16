namespace Playground;

/// <summary>The programs the editor starts with, and the one the .NET runner warms up with.</summary>
public static class Samples
{
    public const string CSharp = """
        using System.Runtime.InteropServices;

        Console.WriteLine($"Hello from {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        Console.WriteLine($".NET {Environment.Version}, user {Environment.UserName}, {Environment.ProcessorCount} CPU");

        var squares = Enumerable.Range(1, 10).Select(i => i * i);
        Console.WriteLine(string.Join(", ", squares));

        Console.WriteLine(await SumAsync([1, 2, 3, 4]));

        static async Task<int> SumAsync(int[] values)
        {
            await Task.Yield();
            return values.Sum();
        }
        """;

    public const string Go = """
        package main

        import (
        	"fmt"
        	"os"
        	"runtime"
        	"syscall"
        )

        func main() {
        	var u syscall.Utsname
        	syscall.Uname(&u)
        	fmt.Printf("Hello from %s/%s, uid %d\n", runtime.GOOS, runtime.GOARCH, os.Getuid())
        	fmt.Println("kernel:", str(u.Release[:]))
        	fmt.Println("reboot:", syscall.Reboot(syscall.LINUX_REBOOT_CMD_RESTART))
        }

        func str(b []int8) string {
        	s := make([]byte, 0, len(b))
        	for _, c := range b {
        		if c == 0 {
        			break
        		}
        		s = append(s, byte(c))
        	}
        	return string(s)
        }
        """;

    /// <summary>What the runner runs before the snapshot, so that what programs commonly use is already compiled in the guest.</summary>
    public const string CSharpWarmup = """
        using System.Runtime.InteropServices;
        using System.Text;

        Console.WriteLine($"{RuntimeInformation.OSDescription} {Environment.Version} {DateTime.Now:O} {3.14:F2} {42:X}");
        var list = new List<int> { 3, 1, 2 };
        list.Sort();
        var dict = list.ToDictionary(i => i.ToString(), i => i * 2.5);
        Console.WriteLine(string.Join(", ", list.Where(i => i > 1).Select(i => i * i).OrderByDescending(i => i)));
        Console.WriteLine(string.Join(", ", dict.Select(kv => $"{kv.Key}={kv.Value}")));
        var sb = new StringBuilder();
        for (int i = 0; i < 10; i++) sb.Append(i).Append(' ');
        Console.WriteLine(sb.ToString().Trim().Split(' ').Length);
        Console.Error.WriteLine("warm");
        Console.WriteLine(await Task.Run(() => 1 + 1));
        record Point(int X, int Y);
        """;
}
