using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsLinux.Engine;
using CsLinux.Oci;
using CsLinux.Tests.Oci;
using Xunit;

namespace CsLinux.Tests.Engine;

/// <summary>
/// A daemon on a port of this computer with the test image in its cache, and the client the tests
/// ask it with (go-linux's engine tests' <c>daemon</c>).
/// </summary>
internal sealed class TestDaemon : IDisposable
{
    /// <summary>How long a test reads a stream of the daemon at most.</summary>
    public static readonly TimeSpan StreamDeadline = TimeSpan.FromMinutes(2);

    public string Dir { get; } = Directory.CreateTempSubdirectory("cslinux-engine-").FullName;
    public DockerDaemon Daemon { get; }
    public IPEndPoint EndPoint { get; }
    public HttpClient Http { get; }
    public OciOptions Cache { get; }

    /// <summary>The test image's ID.</summary>
    public string Image { get; }

    private readonly List<IDisposable> _open = [];

    /// <summary>serveOn: <paramref name="network"/> is what the containers reach outside (null: every public host).</summary>
    public TestDaemon(NetworkConfig? network, bool withNetwork = false)
    {
        Cache = new OciOptions { CacheDirectory = Path.Combine(Dir, "cache") };
        Image = Load(OciKit.TestImage());
        var listed = OciImage.List(Cache).ToList();
        Assert.Single(listed);
        Daemon = DockerDaemon.Listen("tcp://127.0.0.1:0", new EngineOptions
        {
            Images = Cache,
            Network = withNetwork ? network : network ?? new NetworkConfig(),
            MemoryBytes = 128 << 20,
            VolumeDirectory = Path.Combine(Dir, "volumes"),
        });
        EndPoint = IPEndPoint.Parse(Daemon.Host["tcp://".Length..]);
        Http = new HttpClient { BaseAddress = new Uri("http://" + EndPoint), Timeout = StreamDeadline };
    }

    public TestDaemon() : this(new NetworkConfig()) { }

    /// <summary>Puts an image into the daemon's cache, as docker load does, and returns its ID.</summary>
    public string Load(OciKit.Image image)
    {
        using (OciImage.Load(OciKit.LayoutOf(OciKit.NewDir(Dir, "layout-"), image), Cache)) { }
        return image.Manifest["sha256:".Length..];
    }

    public T Keep<T>(T d) where T : IDisposable
    {
        lock (_open) _open.Add(d);
        return d;
    }

    /// <summary>Makes a request with a JSON body, and returns the answer's status and body.</summary>
    public async Task<(HttpStatusCode Status, string Body)> Do(string method, string path, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Do for a request that has to succeed, with the answer read as JSON (null for none).</summary>
    public async Task<JsonNode?> Ask(string method, string path, JsonNode? body = null)
    {
        var (status, answer) = await Do(method, path, body);
        Assert.True((int)status < 300, $"{method} {path}: status {(int)status}: {answer}");
        return answer.Length == 0 ? null : JsonNode.Parse(answer);
    }

    /// <summary>Creates a container of the test image.</summary>
    public async Task<string> Create(string name, JsonObject config)
    {
        config["Image"] ??= Image;
        var created = await Ask("POST", "/v1.47/containers/create?name=" + name, config);
        return created!["Id"]!.GetValue<string>();
    }

    /// <summary>A container of the test image that runs until it is removed.</summary>
    public async Task<string> Running(string name)
    {
        string id = await Create(name, new JsonObject { ["Cmd"] = new JsonArray("while :; do sleep 1; done") });
        await Ask("POST", $"/containers/{id}/start");
        return id;
    }

    public async Task Start(string id) => await Ask("POST", $"/containers/{id}/start");

    /// <summary>Splits a multiplexed stream read to its end into what came on each stream.</summary>
    public static (string Stdout, string Stderr) Streams(byte[] data)
    {
        var o = new StringBuilder();
        var e = new StringBuilder();
        for (int i = 0; i + 8 <= data.Length;)
        {
            int n = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i + 4));
            Assert.True(i + 8 + n <= data.Length, "a stream cut within a frame");
            (data[i] == 2 ? e : o).Append(Encoding.UTF8.GetString(data, i + 8, n));
            i += 8 + n;
        }
        return (o.ToString(), e.ToString());
    }

    public static async Task<(string Stdout, string Stderr)> Streams(Stream s)
    {
        var all = new MemoryStream();
        await s.CopyToAsync(all).WaitAsync(StreamDeadline);
        return Streams(all.ToArray());
    }

    /// <summary>What a container wrote.</summary>
    public async Task<(string Stdout, string Stderr)> Logs(string id)
    {
        using var response = await Http.GetAsync($"/containers/{id}/logs?stdout=1&stderr=1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Streams(await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>
    /// Makes a request whose answer is a stream of both ways, and returns the connection once the
    /// answer's head is read (with <paramref name="upgrading"/> false, behind a head of 200 OK, as
    /// older clients take it): its head and the stream after it.
    /// </summary>
    public async Task<Hijacked> Upgrade(string path, JsonNode? body = null, bool upgrading = true)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(EndPoint);
        var stream = new NetworkStream(socket, ownsSocket: true);
        Keep(stream);
        byte[] raw = Encoding.UTF8.GetBytes(body?.ToJsonString() ?? (upgrading ? "" : "{}"));
        string head = $"POST {path} HTTP/1.1\r\nHost: daemon\r\nContent-Type: application/json\r\nContent-Length: {raw.Length}\r\n"
            + (upgrading ? "Connection: Upgrade\r\nUpgrade: tcp\r\n" : "") + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(raw);
        var answer = new StringBuilder();
        var one = new byte[1];
        using var cts = new CancellationTokenSource(StreamDeadline);
        while (!answer.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, cts.Token) != 1) throw new EndOfStreamException($"{path}: the answer's head ended: {answer}");
            answer.Append((char)one[0]);
        }
        string text = answer.ToString();
        int status = int.Parse(text.AsSpan(9, 3), System.Globalization.CultureInfo.InvariantCulture);
        if (upgrading) Assert.True(status == 101, $"{path}: {text}");
        return new Hijacked(socket, stream, status, text);
    }

    /// <summary>Runs a program in a container and returns its output and exit code.</summary>
    public async Task<(string Stdout, string Stderr, int Code)> Exec(string id, params string[] cmd)
    {
        var created = await Ask("POST", $"/containers/{id}/exec", new JsonObject
        {
            ["Cmd"] = new JsonArray([.. cmd.Select(c => (JsonNode)c)]),
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
        });
        string exec = created!["Id"]!.GetValue<string>();
        var h = await Upgrade($"/exec/{exec}/start", new JsonObject { ["Detach"] = false });
        var (stdout, stderr) = await Streams(h.Stream);
        var state = await Ask("GET", $"/exec/{exec}/json");
        Assert.False(state!["Running"]!.GetValue<bool>(), $"exec of {string.Join(' ', cmd)} still runs after its output ended");
        return (stdout, stderr, state["ExitCode"]!.GetValue<int>());
    }

    /// <summary>Creates an exec in a container and returns its ID.</summary>
    public async Task<string> ExecCreated(string container, JsonObject config)
        => (await Ask("POST", $"/containers/{container}/exec", config))!["Id"]!.GetValue<string>();

    /// <summary>Makes a request and returns once its answer has begun: for an answer that ends later, as that of a wait.</summary>
    public async Task<HttpResponseMessage> Begin(string method, string path)
    {
        var response = Keep(await Http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), HttpCompletionOption.ResponseHeadersRead));
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method} {path}: status {(int)response.StatusCode}");
        return response;
    }

    /// <summary>Reads the answer of a wait to its end: the exit code it tells.</summary>
    public static async Task<int> ExitCodeOf(HttpResponseMessage response)
    {
        var ended = await response.Content.ReadFromJsonAsync<JsonObject>().WaitAsync(StreamDeadline);
        return ended!["StatusCode"]!.GetValue<int>();
    }

    /// <summary>Waits for a container's end and returns its exit code.</summary>
    public async Task<int> Wait(string id) => await ExitCodeOf(await Begin("POST", $"/containers/{id}/wait"));

    /// <summary>A container's state as inspect tells it.</summary>
    public async Task<(string Status, bool Running, int ExitCode)> State(string id)
    {
        var s = (await Ask("GET", $"/containers/{id}/json"))!["State"]!;
        return (s["Status"]!.GetValue<string>(), s["Running"]!.GetValue<bool>(), s["ExitCode"]!.GetValue<int>());
    }

    /// <summary>Follows a container's output from its start, as docker logs -f does.</summary>
    public async Task<Output> Follow(string id)
    {
        var response = await Begin("GET", $"/containers/{id}/logs?follow=1&stdout=1&stderr=1");
        bool raw = response.Content.Headers.ContentType?.MediaType == "application/vnd.docker.raw-stream";
        return new Output(await response.Content.ReadAsStreamAsync(), raw);
    }

    public void Dispose()
    {
        lock (_open)
            for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
        Http.Dispose();
        Daemon.Dispose();
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>A connection a request took over: the answer's status and head, and the stream after it.</summary>
internal sealed record Hijacked(Socket Socket, Stream Stream, int Status, string Head)
{
    public void CloseWrite() => Socket.Shutdown(SocketShutdown.Send);

    public async Task Write(string text) => await Stream.WriteAsync(Encoding.UTF8.GetBytes(text));
}

/// <summary>
/// A container's or an exec's output as it comes: the frames of the API's multiplexed stream, or
/// what a terminal shows, as it is.
/// </summary>
internal sealed class Output(Stream stream, bool raw)
{
    private readonly StringBuilder _stdout = new(), _stderr = new();

    public string Stdout => _stdout.ToString();
    public string Stderr => _stderr.ToString();

    /// <summary>Reads one more piece of the output; false at the stream's end.</summary>
    public async Task<bool> Next()
    {
        using var cts = new CancellationTokenSource(TestDaemon.StreamDeadline);
        if (raw)
        {
            var buf = new byte[4096];
            int n = await stream.ReadAsync(buf, cts.Token);
            _stdout.Append(Encoding.UTF8.GetString(buf, 0, n));
            return n > 0;
        }
        var header = new byte[8];
        if (await stream.ReadAtLeastAsync(header, 8, throwOnEndOfStream: false, cts.Token) < 8) return false;
        var data = new byte[BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4))];
        await stream.ReadExactlyAsync(data, cts.Token);
        (header[0] == 2 ? _stderr : _stdout).Append(Encoding.UTF8.GetString(data));
        return true;
    }

    /// <summary>Reads until the standard output has text, and returns all of it so far.</summary>
    public async Task<string> Until(string text)
    {
        while (!Stdout.Contains(text, StringComparison.Ordinal))
            Assert.True(await Next(), $"the output ended before {text}: {Stdout}, {Stderr}");
        return Stdout;
    }

    /// <summary>Reads to the output's end, and returns all of it.</summary>
    public async Task<(string Stdout, string Stderr)> Rest()
    {
        while (await Next()) { }
        return (Stdout, Stderr);
    }
}

internal static class Json
{
    public static JsonArray Array(params string[] items) => new([.. items.Select(i => (JsonNode)i)]);

    public static string Str(this JsonNode? n) => n!.GetValue<string>();
}
