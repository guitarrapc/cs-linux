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

    /// <summary>The examples the page offers, the first one being the program it starts with.</summary>
    public static readonly (string Name, string Code)[] CSharpExamples =
    [
        ("Hello, cs-linux", CSharp),
        ("Dump and Inspect", """
            // Dump() shows a value in the output and returns it; Inspect() shows one.
            var numbers = Enumerable.Range(1, 5).Select(i => i * i).ToList().Dump("squares");
            new Point(3, 4).Dump();
            Inspect(new { Name = "cs-linux", Arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture });
            Console.WriteLine($"sum = {numbers.Sum().Dump()}");

            record Point(int X, int Y);
            """),
        ("Pattern matching", """
            object[] values = [42, -7, "text", 3.5, null!, new[] { 1, 2, 3 }, (1, "one")];
            foreach (var value in values)
                Console.WriteLine(Describe(value));

            static string Describe(object? value) => value switch
            {
                null => "null",
                int n and > 0 => $"positive int {n}",
                int n => $"int {n}",
                string { Length: var length } => $"string of {length} chars",
                double d when double.IsInteger(d) => $"whole double {d}",
                double d => $"double {d}",
                int[] and [var first, .., var last] => $"array from {first} to {last}",
                (int number, string name) => $"tuple {number} = {name}",
                _ => value.GetType().Name,
            };
            """),
        ("Span and stackalloc", """
            // Look at it as IL and as JIT Asm, in Debug and in Release.
            Span<int> buffer = stackalloc int[8];
            for (int i = 0; i < buffer.Length; i++) buffer[i] = i * 3;
            Console.WriteLine(Sum(buffer));
            Console.WriteLine(Count("hello, playground", 'l'));

            static int Sum(ReadOnlySpan<int> values)
            {
                int total = 0;
                foreach (int v in values) total += v;
                return total;
            }

            static int Count(ReadOnlySpan<char> text, char c) => text.Count(c);
            """),
        ("async and tasks", """
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var results = await Task.WhenAll(Enumerable.Range(1, 4).Select(WorkAsync));
            Console.WriteLine($"{string.Join(", ", results)} in {watch.ElapsedMilliseconds} ms");

            await foreach (var n in CountdownAsync(3))
                Console.WriteLine(n);

            static async Task<int> WorkAsync(int n)
            {
                await Task.Delay(50 * n);
                return n * n;
            }

            static async IAsyncEnumerable<int> CountdownAsync(int from)
            {
                for (int i = from; i > 0; i--)
                {
                    await Task.Yield();
                    yield return i;
                }
            }
            """),
        ("Generic math", """
            using System.Numerics;

            Console.WriteLine(Average<int>([1, 2, 3, 4]));
            Console.WriteLine(Average<double>([1.5, 2.5]));
            Console.WriteLine(Average<decimal>([10m, 20m, 33m]));

            static T Average<T>(T[] values) where T : INumber<T>
            {
                T sum = T.Zero;
                foreach (var v in values) sum += v;
                return sum / T.CreateChecked(values.Length);
            }
            """),
        ("Exceptions", """
            try
            {
                Parse("not a number");
            }
            catch (FormatException e)
            {
                Console.WriteLine($"caught: {e.Message}");
            }
            // Unhandled: the output shows the stack trace and exit code 134, as dotnet does.
            Parse("again");

            static int Parse(string text) => int.Parse(text);
            """),
    ];

    public static readonly (string Name, string Code)[] GoExamples =
    [
        ("Hello, cs-linux", Go),
        ("Fibonacci closure", """
            package main

            import "fmt"

            // fib returns a function that returns the next Fibonacci number on each call.
            func fib() func() int {
            	a, b := 0, 1
            	return func() int {
            		r := a
            		a, b = b, a+b
            		return r
            	}
            }

            func main() {
            	next := fib()
            	for i := 0; i < 12; i++ {
            		fmt.Print(next(), " ")
            	}
            	fmt.Println()
            }
            """),
        ("Goroutines and channels", """
            package main

            import (
            	"fmt"
            	"sync"
            )

            func main() {
            	jobs := make(chan int)
            	results := make(chan string)
            	var wg sync.WaitGroup
            	for w := 1; w <= 3; w++ {
            		wg.Add(1)
            		go func(id int) {
            			defer wg.Done()
            			for n := range jobs {
            				results <- fmt.Sprintf("worker %d: %d squared is %d", id, n, n*n)
            			}
            		}(w)
            	}
            	go func() {
            		for i := 1; i <= 6; i++ {
            			jobs <- i
            		}
            		close(jobs)
            	}()
            	go func() {
            		wg.Wait()
            		close(results)
            	}()
            	count := 0
            	for r := range results {
            		fmt.Println(r)
            		count++
            	}
            	fmt.Println(count, "results")
            }
            """),
        ("Prime sieve", """
            package main

            import "fmt"

            // A pipeline of goroutines: each one filters out the multiples of one prime.
            func generate(ch chan<- int) {
            	for i := 2; ; i++ {
            		ch <- i
            	}
            }

            func filter(in <-chan int, out chan<- int, prime int) {
            	for {
            		if i := <-in; i%prime != 0 {
            			out <- i
            		}
            	}
            }

            func main() {
            	ch := make(chan int)
            	go generate(ch)
            	for i := 0; i < 15; i++ {
            		prime := <-ch
            		fmt.Println(prime)
            		next := make(chan int)
            		go filter(ch, next, prime)
            		ch = next
            	}
            }
            """),
        ("Generics", """
            package main

            import (
            	"cmp"
            	"fmt"
            )

            type Number interface {
            	~int | ~int64 | ~float64
            }

            func Sum[T Number](values []T) T {
            	var total T
            	for _, v := range values {
            		total += v
            	}
            	return total
            }

            func Max[T cmp.Ordered](a, b T) T {
            	if a > b {
            		return a
            	}
            	return b
            }

            func main() {
            	fmt.Println(Sum([]int{1, 2, 3}), Sum([]float64{1.5, 2.25}))
            	fmt.Println(Max("go", "cs"), Max(3, 7))
            }
            """),
        ("Time and sleep", """
            package main

            import (
            	"fmt"
            	"time"
            )

            func main() {
            	start := time.Now()
            	for i := 3; i > 0; i-- {
            		fmt.Println(i)
            		time.Sleep(200 * time.Millisecond)
            	}
            	fmt.Println("done after", time.Since(start).Round(10*time.Millisecond))
            	fmt.Println("the guest's clock:", start.Format(time.RFC3339))
            }
            """),
        ("Files and processes", """
            package main

            import (
            	"fmt"
            	"os"
            	"os/exec"
            )

            // The program runs in a machine of its own: what it writes is gone after the run.
            func main() {
            	err := os.WriteFile("/tmp/hello.txt", []byte("written in the guest\n"), 0o644)
            	fmt.Println("write:", err)
            	b, _ := os.ReadFile("/tmp/hello.txt")
            	fmt.Print("read: ", string(b))
            	out, err := exec.Command("/bin/uname", "-a").CombinedOutput()
            	fmt.Print("uname: ", string(out), err, "\n")
            	host, _ := os.Hostname()
            	fmt.Println("hostname:", host, "pid:", os.Getpid())
            }
            """),
    ];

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
        list.Dump("list");
        new Point(1, 2).Dump();
        Inspect(42);
        record Point(int X, int Y);
        """;
}
