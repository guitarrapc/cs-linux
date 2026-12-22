using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;

namespace CsLinux.Tests;

// Regression tests for the reliability bugs an external review found (Dec 2026): a copy whose
// destination fails must not hang, a constructor that throws must not leave the machine on its
// network, and RunAsync's cancellation registration must not keep a disposed machine alive.
public sealed class ReviewFixesTests
{
    /// <summary>A destination that fails mid-copy fails the copy with that error, promptly, instead of hanging until cancellation (P1-2).</summary>
    [Fact]
    public async Task CopyFromSurfacesADestinationFailureWithoutHanging()
    {
        using var vm = new Machine(new MachineConfig { ExecTimeout = TimeSpan.FromSeconds(60) });
        _ = vm.RunAsync();
        using (var boot = new CancellationTokenSource(TimeSpan.FromSeconds(120)))
            await vm.ExecAsync(new GuestCommand("true"), boot.Token);
        // More than the 256 KiB receive buffer, so the output task is what blocks if nothing kills it.
        await vm.WriteFileAsync("/tmp/big", new byte[2 * 1024 * 1024]);

        // A generous token: the copy must fail on its own well before it, not wait for it.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var e = await Assert.ThrowsAnyAsync<IOException>(() => vm.CopyFromAsync("/tmp/big", new FailingStream(), cts.Token));
        Assert.IsNotType<TaskCanceledException>(e);
        Assert.False(cts.IsCancellationRequested, "the copy should have failed before the timeout, not waited for it");
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanWrite => true;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("the destination is full");
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
    }

    /// <summary>A constructor that throws after validation leaves no trace on a network it would have joined (P1-3).</summary>
    [Fact]
    public void AFailedConstructorDoesNotPolluteTheNetwork()
    {
        var network = new MachineNetwork();
        // Gpu without a Display is refused; it must not leave "db" taken on the network.
        Assert.Throws<ArgumentException>(() =>
            new Machine(new MachineConfig { BootTemplate = false, Gpu = true, Network = { Join = network, Name = "db" } }));

        // The same name joins now, which means the failed machine left nothing behind.
        using var ok = new Machine(new MachineConfig { BootTemplate = false, Network = { Join = network, Name = "db" } });

        // The device-config checks still fire.
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { BootTemplate = false, Va = true }));
        Assert.Throws<ArgumentException>(() => new Machine(new MachineConfig { BootTemplate = false, Wayland = true }));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MakeAndDrop(CancellationToken token)
    {
        var m = new Machine(new MachineConfig { BootTemplate = false });
        var run = m.RunAsync(token);
        m.ExecAsync("true").GetAwaiter().GetResult();
        m.Dispose();
        // Let RunAsync finish and its async state machine be torn down, so the only thing that
        // could still root the machine is the token's registration, which is what this checks.
        // (An unobserved run task kept the machine alive and made the collection check flaky under
        // a loaded parallel run.)
        run.Wait(TimeSpan.FromSeconds(30));
        return new WeakReference(m);
    }

    /// <summary>A disposed machine is collectible even while a cancellation token it ran with lives on (P2-1).</summary>
    [Fact]
    public void ADisposedMachineIsNotHeldByALiveRunToken()
    {
        using var longLived = new CancellationTokenSource();
        // The machine is made and dropped on a dedicated thread that is then joined, and this test
        // is synchronous: so neither that thread's stack nor an async continuation on a thread-pool
        // thread can still hold the machine when the check runs. With the registration disposed at
        // shutdown, the only thing that could root it is the token, which is what this checks.
        WeakReference w = null!;
        var maker = new Thread(() => w = MakeAndDrop(longLived.Token));
        maker.Start();
        maker.Join();
        // Collection is observed, not timed. Dispose interrupts the kernel's threads but only joins
        // them for a few seconds; under a loaded parallel run a thread can stay in kernel code a
        // while longer, and its stack keeps the machine alive until it leaves — nothing to do with
        // the token. So this polls, with a full blocking collect each round, up to a generous
        // ceiling the threads are sure to have left within; it exits as soon as the machine is
        // gone (well under a second in the normal case). A machine the live token still rooted
        // would never be collected, however long this waited.
        var deadline = Stopwatch.StartNew();
        while (w.IsAlive && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            Thread.Sleep(150);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        }
        Assert.False(w.IsAlive, "the disposed machine is still reachable from the live token's registration");
        GC.KeepAlive(longLived);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CloseWithoutAnAnswer()
    {
        var host = new VsockHost(static _ => { });
        host.GuestReady(3, 65536);
        var accepted = new TaskCompletionSource<VsockConnection>();
        host.Listen(1000, accepted.SetResult);
        host.HandlePacket(VsockHost.Encode(new VsockHost.Header
        {
            SrcCid = 3, DstCid = VsockHost.HostCid, SrcPort = 50000, DstPort = 1000, Type = VsockHost.TypeStream, Op = VsockHost.OpRequest, BufAlloc = 1 << 18,
        }, []));
        accepted.Task.GetAwaiter().GetResult().Dispose();
        host.Close();
        return new WeakReference(host);
    }

    /// <summary>A connection closed just before its machine, with no answer from the guest, holds the machine no longer than that.</summary>
    [Fact]
    public async Task AConnectionBeingClosedDoesNotHoldItsMachine()
    {
        var w = CloseWithoutAnAnswer();
        // Well within VsockHost.CloseTimeout.
        for (int i = 0; i < 30 && w.IsAlive; i++)
        {
            await Task.Delay(100);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        }
        Assert.False(w.IsAlive, "the machine's vsock is still reachable");
    }
}
