using System.Buffers.Binary;

namespace CsLinux.Sandbox;

// What the machine's process asks the engine for: snapshots and trims.
internal sealed partial class EngineProcess
{
    private ulong _lastNumber;
    private Request? _request;

    /// <summary>
    /// A snapshot or a trim the engine was asked for. The engine answers one whose caller gave up
    /// too, perhaps after the next was asked for, so its replies carry the number, and those to any
    /// other request than the current one are dropped.
    /// </summary>
    private abstract class Request(ulong number)
    {
        public readonly ulong Number = number;
        public abstract void Fail(Exception e);
    }

    private sealed class Request<T>(ulong number) : Request(number)
    {
        public readonly TaskCompletionSource<T> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>A snapshot's memory so far.</summary>
        public readonly List<MachineSnapshot.PageRun> Runs = [];
        public override void Fail(Exception e) => Done.TrySetException(e);
    }

    /// <summary>One at a time, trims included (the machine's gate). A new request supersedes one whose caller gave up.</summary>
    public Task<MachineSnapshot> SnapshotAsync(CancellationToken cancellationToken = default) => AskAsync<MachineSnapshot>(EngineWire.Snapshot, cancellationToken);

    public Task<MemoryTrim> TrimAsync(CancellationToken cancellationToken = default) => AskAsync<MemoryTrim>(EngineWire.Trim, cancellationToken);

    private async Task<T> AskAsync<T>(uint op, CancellationToken cancellationToken)
    {
        var request = new Request<T>(Interlocked.Increment(ref _lastNumber));
        Volatile.Write(ref _request, request);
        try
        {
            var number = new byte[EngineWire.NumberBytes];
            BinaryPrimitives.WriteUInt64LittleEndian(number, request.Number);
            Send(EngineWire.Message(op, number));
            return await request.Done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Given up: what still comes for it is dropped, and what came is let go.
            Interlocked.CompareExchange(ref _request, null, request);
        }
    }

    /// <summary>The last request's number; the first is 1. For tests.</summary>
    internal ulong LastNumber => Volatile.Read(ref _lastNumber);

    /// <summary>The current request, if a reply is to it; null for one to an earlier request.</summary>
    private Request? Replied(ref ReadOnlySpan<byte> body)
    {
        if (body.Length < EngineWire.NumberBytes) throw new InvalidDataException("a reply without its request's number");
        ulong number = BinaryPrimitives.ReadUInt64LittleEndian(body);
        body = body[EngineWire.NumberBytes..];
        if (number == 0 || number > LastNumber) throw new InvalidDataException("a reply to a request that was not made");
        return Volatile.Read(ref _request) is { } r && r.Number == number ? r : null;
    }

    private Request<T>? Replied<T>(ref ReadOnlySpan<byte> body) => Replied(ref body) switch
    {
        null => null,
        Request<T> r => r,
        _ => throw new InvalidDataException("a reply to another kind of request"),
    };
}
