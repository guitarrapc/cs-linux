using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace CsLinux.Engine;

/// <summary>
/// One request of HTTP/1.1, as the Docker Engine API's clients send them: the engine serves its
/// own connections, since attach and exec take a connection over for a stream of both ways
/// (with or without an <c>Upgrade</c> header), which a framework's server does not offer.
/// </summary>
internal sealed class HttpRequest
{
    public required string Method { get; init; }
    /// <summary>The path, without the API's version ("/v1.47") and the query, unescaped.</summary>
    public required string Path { get; set; }
    public required Dictionary<string, string> Query { get; init; }
    public required Dictionary<string, string> Headers { get; init; }
    public required Stream Body { get; init; }
    /// <summary>A path segment the route matched ({id}, {name...}).</summary>
    public Dictionary<string, string> Values { get; } = [];
    /// <summary>
    /// Watches the connection for the client's going (an answer that waits: wait, logs that
    /// follow): the token is canceled then. The connection carries no request after this one.
    /// </summary>
    public Func<CancellationToken> WatchClose { get; set; } = () => CancellationToken.None;

    public string Q(string name) => Query.TryGetValue(name, out var v) ? v : "";

    /// <summary>A member of the query as the API's clients write a true one.</summary>
    public bool Flag(string name) => Q(name) is "1" or "true" or "True";

    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

/// <summary>An error with the HTTP status the API answers it with.</summary>
public sealed class EngineException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;

    internal static EngineException NotFound(string message) => new(404, message);
    internal static EngineException Conflict(string message) => new(409, message);
    internal static EngineException BadRequest(string message) => new(400, message);
}

/// <summary>The answer to a request: written once, as a whole, as a stream, or as a taken-over connection.</summary>
internal sealed class HttpResponse(Stream connection)
{
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The answer has begun: a failure can no longer change its status.</summary>
    public bool Started { get; private set; }
    /// <summary>The connection was taken over: it carries no more requests.</summary>
    public bool Hijacked { get; private set; }
    /// <summary>The connection carries no more requests (a stream whose end is the connection's).</summary>
    public bool Close { get; private set; }

    public void Header(string name, string value) => _headers[name] = value;

    /// <summary>The answer to a HEAD: its head says what a GET's would, without the body, which would be read as the next answer.</summary>
    public bool HeadOnly { get; init; }

    /// <summary>The connection, for an answer that took it over.</summary>
    public Stream Connection => connection;

    private void Head(int status, long? length, bool chunked)
    {
        if (Started) throw new InvalidOperationException("the answer has begun");
        Started = true;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {status} {Reason(status)}\r\n");
        sb.Append("Api-Version: ").Append(DockerEngine.ApiVersion).Append("\r\nOstype: linux\r\nServer: cs-linux\r\n");
        sb.Append("Date: ").Append(DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture)).Append("\r\n");
        foreach (var (k, v) in _headers) sb.Append(k).Append(": ").Append(v).Append("\r\n");
        // Said, or the client sends its next request on a connection about to end.
        if (Close) sb.Append("Connection: close\r\n");
        if (chunked) sb.Append("Transfer-Encoding: chunked\r\n");
        else if (length is long n) sb.Append(CultureInfo.InvariantCulture, $"Content-Length: {n}\r\n");
        sb.Append("\r\n");
        connection.Write(Encoding.ASCII.GetBytes(sb.ToString()));
    }

    /// <summary>Answers with a body as a whole (none for 204 and 304).</summary>
    public void Send(int status, ReadOnlySpan<byte> body = default)
    {
        Head(status, status is 204 or 304 ? null : body.Length, chunked: false);
        if (body.Length > 0 && !HeadOnly) connection.Write(body);
        connection.Flush();
    }

    /// <summary>Answers with a JSON document.</summary>
    public void Json(int status, JsonNode? document)
    {
        Header("Content-Type", "application/json");
        Send(status, Encoding.UTF8.GetBytes((document?.ToJsonString() ?? "null") + "\n"));
    }

    /// <summary>Answers with a body written as it comes: chunked; its end is <see cref="ChunkedStream.Dispose"/>.</summary>
    public ChunkedStream Stream(int status, string contentType)
    {
        Header("Content-Type", contentType);
        Head(status, null, chunked: true);
        connection.Flush();
        return new ChunkedStream(connection);
    }

    /// <summary>
    /// Takes the connection over for a stream of both ways (attach, exec): the answer says so, and
    /// from then on the connection carries the program's input and output.
    /// </summary>
    public void Hijack(HttpRequest request, string contentType)
    {
        if (Started) throw new InvalidOperationException("the answer has begun");
        Started = Hijacked = true;
        // Read any unread request body (the attach/exec config, Content-Length bounded) before the
        // connection becomes the raw stream. Unread inbound data makes Windows answer the eventual
        // socket close with an RST, which the client sees as a forcibly-closed connection.
        request.Body.CopyTo(System.IO.Stream.Null);
        string answer = request.Header("Upgrade") is { Length: > 0 }
            ? $"HTTP/1.1 101 UPGRADED\r\nContent-Type: {contentType}\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"
            : $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\n\r\n";
        connection.Write(Encoding.ASCII.GetBytes(answer));
        connection.Flush();
    }

    /// <summary>Has the connection end with this answer.</summary>
    public void CloseAfter() => Close = true;

    private static string Reason(int status) => status switch
    {
        200 => "OK", 201 => "Created", 204 => "No Content", 304 => "Not Modified", 400 => "Bad Request",
        403 => "Forbidden", 404 => "Not Found", 409 => "Conflict", 500 => "Internal Server Error", _ => "Status",
    };
}

/// <summary>A body of chunked transfer coding, as it is written.</summary>
internal sealed class ChunkedStream(Stream inner) : Stream
{
    private bool _ended;

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0) return;
        inner.Write(Encoding.ASCII.GetBytes(buffer.Length.ToString("x", CultureInfo.InvariantCulture) + "\r\n"));
        inner.Write(buffer);
        inner.Write("\r\n"u8);
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Flush() => inner.Flush();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_ended)
        {
            _ended = true;
            try
            {
                inner.Write("0\r\n\r\n"u8);
                inner.Flush();
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Reads requests from a connection, and serves them one after another.</summary>
internal static class HttpConnection
{
    private const int MaxHead = 1 << 20;

    public static async Task ServeAsync(Stream raw, Func<HttpRequest, HttpResponse, Task> handle, CancellationToken ct)
    {
        var conn = new BufferedReader(raw);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // A client's connection is quiet between its requests most of the time: that wait
                // holds no thread (a blocked thread-pool thread delays all else queued there).
                if (!await conn.FillAsync().ConfigureAwait(false)) return;
                var request = ReadRequest(conn);
                if (request is null) return;
                var response = new HttpResponse(conn) { HeadOnly = request.Method == "HEAD" };
                // A client that goes away while its answer waits ends the wait: the connection's
                // reading tells, once the request's body has been read.
                using var aborted = new CancellationTokenSource();
                request.WatchClose = () =>
                {
                    response.CloseAfter();
                    request.Body.CopyTo(Stream.Null);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var one = new byte[1];
                            while (await conn.ReadAsync(one).ConfigureAwait(false) > 0) { }
                        }
                        catch (Exception)
                        {
                        }
                        try { aborted.Cancel(); } catch (ObjectDisposedException) { }
                    });
                    return aborted.Token;
                };
                await handle(request, response).ConfigureAwait(false);
                if (response.Hijacked || response.Close) return;
                // What of the body the handler did not read goes, for the next request.
                request.Body.CopyTo(Stream.Null);
                if (string.Equals(request.Header("Connection"), "close", StringComparison.OrdinalIgnoreCase)) return;
            }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            conn.Dispose();
        }
    }

    private static HttpRequest? ReadRequest(BufferedReader conn)
    {
        string? line = conn.ReadLine(MaxHead);
        while (line == "") line = conn.ReadLine(MaxHead);
        if (line is null) return null;
        var parts = line.Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) throw new IOException("not a request of HTTP/1.1: " + line);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int size = 0;
        while (true)
        {
            string h = conn.ReadLine(MaxHead) ?? throw new IOException("the request's head ended early");
            if (h.Length == 0) break;
            if ((size += h.Length) > MaxHead) throw new IOException("the request's head is too long");
            int colon = h.IndexOf(':');
            if (colon <= 0) continue;
            string name = h[..colon].Trim(), value = h[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var before) ? before + ", " + value : value;
        }
        string target = parts[1];
        int q = target.IndexOf('?');
        string path = Uri.UnescapeDataString(q < 0 ? target : target[..q]);
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (q >= 0)
        {
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                string k = Unescape(eq < 0 ? pair : pair[..eq]), v = eq < 0 ? "" : Unescape(pair[(eq + 1)..]);
                query.TryAdd(k, v);
            }
        }
        Stream body;
        if (headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            body = new ChunkedReader(conn);
        else if (headers.TryGetValue("Content-Length", out var cl) && long.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out long n))
            body = new LengthReader(conn, n);
        else
            body = new LengthReader(conn, 0);
        return new HttpRequest { Method = parts[0], Path = path, Query = query, Headers = headers, Body = body };
    }

    private static string Unescape(string s) => WebUtility.UrlDecode(s);
}

/// <summary>A connection read through a buffer: the head line by line, then a body, then a stream.</summary>
internal sealed class BufferedReader(Stream inner) : Stream
{
    private readonly byte[] _buf = new byte[16384];
    private int _pos, _end;

    public Stream Inner => inner;

    private bool Fill()
    {
        if (_pos < _end) return true;
        _pos = 0;
        _end = inner.Read(_buf, 0, _buf.Length);
        return _end > 0;
    }

    /// <summary>Waits until a byte is buffered, holding no thread; false at the end of the connection.</summary>
    public async ValueTask<bool> FillAsync()
    {
        if (_pos < _end) return true;
        _pos = 0;
        _end = await inner.ReadAsync(_buf).ConfigureAwait(false);
        return _end > 0;
    }

    public string? ReadLine(int max)
    {
        var line = new List<byte>();
        while (true)
        {
            if (!Fill()) return line.Count == 0 ? null : throw new IOException("the connection ended in a line");
            byte b = _buf[_pos++];
            if (b == '\n') break;
            line.Add(b);
            if (line.Count > max) throw new IOException("a line of the request is too long");
        }
        if (line.Count > 0 && line[^1] == '\r') line.RemoveAt(line.Count - 1);
        return Encoding.Latin1.GetString(line.ToArray());
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        if (_pos < _end)
        {
            int n = Math.Min(buffer.Length, _end - _pos);
            _buf.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        return inner.Read(buffer);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        if (_pos < _end)
        {
            int n = Math.Min(buffer.Length, _end - _pos);
            _buf.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);
    public override void Flush() => inner.Flush();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>A body of a known length.</summary>
internal sealed class LengthReader(Stream inner, long length) : ReadOnlyStream
{
    private long _left = length;

    public override int Read(Span<byte> buffer)
    {
        if (_left == 0 || buffer.Length == 0) return 0;
        int n = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
        if (n == 0) throw new IOException("the connection ended in the request's body");
        _left -= n;
        return n;
    }
}

/// <summary>A body of chunked transfer coding, as it is read.</summary>
internal sealed class ChunkedReader(BufferedReader inner) : ReadOnlyStream
{
    private long _left;
    private bool _done;

    public override int Read(Span<byte> buffer)
    {
        if (_done || buffer.Length == 0) return 0;
        if (_left == 0)
        {
            string size = inner.ReadLine(4096) ?? throw new IOException("the connection ended in a chunked body");
            int semi = size.IndexOf(';');
            if (semi >= 0) size = size[..semi];
            _left = long.Parse(size.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (_left == 0)
            {
                // The trailer, to its empty line.
                while (!string.IsNullOrEmpty(inner.ReadLine(1 << 16))) { }
                _done = true;
                return 0;
            }
        }
        int n = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
        if (n == 0) throw new IOException("the connection ended in a chunked body");
        _left -= n;
        if (_left == 0) inner.ReadLine(16);
        return n;
    }
}

internal abstract class ReadOnlyStream : Stream
{
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
