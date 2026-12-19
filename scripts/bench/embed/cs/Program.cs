// Time to the first result of a machine embedded in a program, as an application that runs one
// command per process (a function's cold start) sees it: new Machine, RunAsync, the first
// ExecAsync's output, then a second ExecAsync. Prints "FIRST_MS SECOND_MS", measured from Main.
using System.Diagnostics;
using CsLinux;

var sw = Stopwatch.StartNew();
using var vm = new Machine(new MachineConfig());
_ = vm.RunAsync();
var r = await vm.ExecAsync("sh", "-c", "uname -m");
double first = sw.Elapsed.TotalMilliseconds;
if (r.Stdout.Trim() != "aarch64") throw new InvalidOperationException($"unexpected output: {r.Stdout}");
sw.Restart();
await vm.ExecAsync("true");
Console.WriteLine($"{first:F1} {sw.Elapsed.TotalMilliseconds:F1}");
