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
        _ = m.RunAsync(token);
        m.ExecAsync("true").GetAwaiter().GetResult();
        m.Dispose();
        return new WeakReference(m);
    }

    /// <summary>A disposed machine is collectible even while a cancellation token it ran with lives on (P2-1).</summary>
    [Fact]
    public async Task ADisposedMachineIsNotHeldByALiveRunToken()
    {
        using var longLived = new CancellationTokenSource();
        var w = MakeAndDrop(longLived.Token);
        // Collection is observed, not timed: a full blocking collect each round, with a short wait
        // for the machine's own background work to unwind, so the check does not race it under a
        // loaded test run. With the registration disposed at shutdown the token roots it no longer.
        for (int i = 0; i < 40 && w.IsAlive; i++)
        {
            await Task.Delay(100);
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
