using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using CsLinux.Sandbox;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace CsLinux.Tests;

// The thread that waits is what is tested.
#pragma warning disable xUnit1031

/// <summary>Who reads the control socket of a machine whose engine is a process of its own.</summary>
[SupportedOSPlatform("linux")]
public class MessagePumpTests
{
    private const uint Any = 1, OnlyReader = 2;
    private const int LongGraceMs = 2000;

    /// <summary>A pump, its reader thread, and the other end of its socket.</summary>
    private sealed class Kit : IDisposable
    {
        private readonly SafeFileHandle _mine, _theirs;
        private readonly Thread _thread;
        public readonly MessagePump Pump;
        public readonly ConcurrentQueue<(int Value, Thread By)> Got = new();
        public volatile bool Blocked;
        public Exception? Failure;
        public uint Changes;

        /// <summary>
        /// The reader thread takes the socket back once nobody waited for its grace, and a wait is then
        /// refused. A test that expects to wait itself takes one that no pause of its thread outlasts.
        /// </summary>
        public Kit(int graceMs)
        {
            (_mine, _theirs) = EngineProcess.SocketPair();
            Pump = new MessagePump((int)_mine.DangerousGetHandle(), graceMs);
            _thread = new Thread(() =>
            {
                try
                {
                    Pump.Run((_, body) =>
                    {
                        Add(body);
                        return Blocked;
                    });
                }
                catch (Exception e)
                {
                    Failure = e;
                }
            }) { IsBackground = true };
            _thread.Start();
        }

        public Thread Reader => _thread;

        private void Add(ReadOnlySpan<byte> body) => Got.Enqueue((BinaryPrimitives.ReadInt32LittleEndian(body), Thread.CurrentThread));

        /// <summary>The handler of a thread that waits.</summary>
        public bool Take(uint op, ReadOnlySpan<byte> body)
        {
            if (op == OnlyReader) return false;
            Add(body);
            return true;
        }

        public bool Wait(int ms) => Pump.WaitFor(() => Volatile.Read(ref Changes), 0, Take, ms < 0 ? -1 : ms * 1_000_000L);

        public void Send(int value, uint op = Any)
        {
            var body = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(body, value);
            Assert.True(Fd.SendAll((int)_theirs.DangerousGetHandle(), EngineWire.Message(op, body)));
        }

        public void SendRaw(byte[] data) => Assert.True(Fd.SendAll((int)_theirs.DangerousGetHandle(), data));

        public void Until(Func<bool> done, string what)
        {
            for (var t = Stopwatch.StartNew(); !done(); Thread.Sleep(1)) Assert.True(t.Elapsed < TimeSpan.FromSeconds(20), what);
        }

        /// <summary>Has the reader thread leave the socket to this thread, which then reads the next message itself.</summary>
        public void Lead()
        {
            Blocked = true;
            for (int i = -1; !Wait(0); i--)
            {
                Assert.True(i > -100, "the reader thread does not leave the socket");
                int count = Got.Count;
                Send(i);
                Until(() => Got.Count > count, "a message is lost");
                // It leaves just after it handled the message.
                Thread.Sleep(1);
            }
            Blocked = false;
            Got.Clear();
        }

        public void End()
        {
            _theirs.Dispose();
            Assert.True(_thread.Join(TimeSpan.FromSeconds(20)), "the reader thread goes on after the end");
        }

        public void Dispose()
        {
            _theirs.Dispose();
            _thread.Join(TimeSpan.FromSeconds(20));
            Pump.Dispose();
            _mine.Dispose();
        }
    }

    [Fact]
    public void AWaitingThreadReadsForItself()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var kit = new Kit(LongGraceMs);
        kit.Lead();
        // Long enough for the reader thread to sleep until it is called.
        var later = Task.Delay(100).ContinueWith(_ => kit.Send(7));
        Assert.True(kit.Wait(20_000));
        later.Wait();
        Assert.Equal((7, Thread.CurrentThread), Assert.Single(kit.Got));
        // Nobody waits now: the reader thread takes over.
        kit.Send(8);
        kit.Until(() => kit.Got.Count == 2, "the reader thread does not read again");
        Assert.Equal((8, kit.Reader), kit.Got.Last());
    }

    [Fact]
    public void WhatAWaitingThreadMayNotHandleIsTheReaderThreads()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var kit = new Kit(LongGraceMs);
        kit.Lead();
        kit.Send(1);
        kit.Send(2, OnlyReader);
        kit.Send(3);
        kit.Until(() =>
        {
            kit.Wait(1);
            return kit.Got.Count == 3;
        }, "a message is lost");
        Assert.Equal([1, 2, 3], kit.Got.Select(g => g.Value));
        Assert.Equal(kit.Reader, kit.Got.ElementAt(1).By);
    }

    [Fact]
    public void AWaitEndsWithTheTimeAChangeOrTheStream()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var kit = new Kit(LongGraceMs);
        kit.Lead();
        var t = Stopwatch.StartNew();
        Assert.True(kit.Wait(50));
        Assert.InRange(t.ElapsedMilliseconds, 45, 10_000);

        kit.Lead();
        var change = Task.Delay(50).ContinueWith(_ =>
        {
            Volatile.Write(ref kit.Changes, 1);
            kit.Pump.Wake();
        });
        Assert.True(kit.Wait(-1));
        change.Wait();
        Assert.True(kit.Wait(-1), "a change before the wait is not seen");
        kit.Changes = 0;

        kit.Lead();
        var end = Task.Delay(50).ContinueWith(_ => kit.End());
        Assert.True(kit.Wait(-1));
        end.Wait();
        Assert.Null(kit.Failure);
        Assert.False(kit.Wait(-1), "a thread waits for a stream that ended");
    }

    /// <summary>A change made as a wait begins ends it: one that is missed would last the whole time.</summary>
    [Fact]
    public void NoChangeIsMissedAsAWaitBegins()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var kit = new Kit(LongGraceMs);
        kit.Lead();
        const int rounds = 20_000;
        int seen = 0;
        var changer = new Thread(() =>
        {
            for (int i = 1; i <= rounds; i++)
            {
                while (Volatile.Read(ref seen) != i - 1) Thread.SpinWait(1);
                Thread.SpinWait(i % 64);
                Volatile.Write(ref kit.Changes, (uint)i);
                kit.Pump.Wake();
            }
        }) { IsBackground = true };
        changer.Start();
        for (uint i = 1; i <= rounds; i++)
        {
            var t = Stopwatch.StartNew();
            while (Volatile.Read(ref kit.Changes) != i)
            {
                Assert.True(t.Elapsed < TimeSpan.FromSeconds(30), $"change {i} was missed");
                kit.Pump.WaitFor(() => Volatile.Read(ref kit.Changes), i - 1, kit.Take, 60_000_000_000);
            }
            Volatile.Write(ref seen, (int)i);
        }
        Assert.True(changer.Join(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void AMessageNoOneSendsEndsTheReaderThread()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var kit = new Kit(LongGraceMs);
        kit.Lead();
        kit.SendRaw([1, 0, 0, 0, 255, 255, 255, 255]);
        Assert.True(kit.Wait(20_000));
        Assert.True(kit.Reader.Join(TimeSpan.FromSeconds(20)));
        Assert.IsType<InvalidDataException>(kit.Failure);
        Assert.False(kit.Wait(-1));
    }

    [Fact]
    public void EveryMessageIsHandledOnceAndInOrder()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var kit = new Kit(1);
        const int count = 30_000;
        var random = new Random(1);
        var gaps = Enumerable.Range(0, count).Select(_ => random.Next(200) switch { 0 => 2, < 20 => 1, _ => 0 }).ToArray();
        var sender = Task.Run(() =>
        {
            for (int i = 0; i < count; i++)
            {
                kit.Send(i, i % 97 == 0 ? OnlyReader : Any);
                if (gaps[i] == 2) Thread.Sleep(1);
                else if (gaps[i] == 1) Thread.SpinWait(2000);
            }
        });
        // Two threads that wait now and then, and are elsewhere in between.
        void Waiter()
        {
            while (kit.Got.Count < count)
            {
                kit.Blocked = true;
                if (!kit.Wait(5)) Thread.Sleep(0);
                kit.Blocked = false;
                Thread.SpinWait(500);
            }
        }
        var waiters = new[] { new Thread(Waiter) { IsBackground = true }, new Thread(Waiter) { IsBackground = true } };
        foreach (var w in waiters) w.Start();
        Assert.True(sender.Wait(TimeSpan.FromSeconds(60)));
        kit.Until(() => kit.Got.Count >= count, "messages are lost");
        foreach (var w in waiters) Assert.True(w.Join(TimeSpan.FromSeconds(20)));
        Assert.Equal(Enumerable.Range(0, count), kit.Got.Select(g => g.Value));
        Assert.True(kit.Got.Count(g => g.By != kit.Reader) > 0, "no waiting thread read anything");
    }
}
