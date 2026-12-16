using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Npgsql;
using RedisPostgres;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
using var loggerFactory = LoggerFactory.Create(b => b.AddConfiguration(builder.Configuration.GetSection("Logging")).AddSimpleConsole(o => o.SingleLine = true));
var log = loggerFactory.CreateLogger("Guests");

// Redis and PostgreSQL, each in a cs-linux machine of this process, started side by side.
// A connection string in the configuration (ConnectionStrings:Redis, ConnectionStrings:Postgres)
// uses that server instead, such as one that `cslinux --image redis:7-alpine -p 6379:6379` serves.
var guests = builder.Configuration.GetSection("Guests");
string? dataDirectory = guests["DataDirectory"] is { Length: > 0 } d ? Path.GetFullPath(d, builder.Environment.ContentRootPath) : null;
string postgresPassword = guests["Postgres:Password"] ?? "cs-linux";
var clock = Stopwatch.StartNew();

Task<GuestServer>? redisGuest = builder.Configuration.GetConnectionString("Redis") is { Length: > 0 } ? null
    : GuestServer.StartAsync(new GuestServerOptions
    {
        Name = "redis",
        Image = guests["Redis:Image"] ?? "redis:7-alpine",
        Port = 6379,
        MemoryMiB = guests.GetValue("Redis:MemoryMiB", 256),
        DataDirectory = dataDirectory,
        // The image's volume: redis saves its dataset there (on SIGTERM, and every so often).
        DataPath = "/data",
    }, log);
Task<GuestServer>? postgresGuest = builder.Configuration.GetConnectionString("Postgres") is { Length: > 0 } ? null
    : GuestServer.StartAsync(new GuestServerOptions
    {
        Name = "postgres",
        Image = guests["Postgres:Image"] ?? "postgres:17-alpine",
        Port = 5432,
        MemoryMiB = guests.GetValue("Postgres:MemoryMiB", 512),
        DataDirectory = dataDirectory,
        DataPath = "/var/lib/postgresql/data",
        // The disk's root has lost+found, and initdb wants an empty directory.
        Env = [$"POSTGRES_PASSWORD={postgresPassword}", "PGDATA=/var/lib/postgresql/data/pgdata"],
    }, log);

GuestServer? redis = redisGuest is null ? null : await redisGuest;
GuestServer? postgres = postgresGuest is null ? null : await postgresGuest;
log.LogInformation("guests ready in {Elapsed} ms", clock.ElapsedMilliseconds);

string redisConnection = redis is null ? builder.Configuration.GetConnectionString("Redis")! : $"{redis.EndPoint},abortConnect=false";
string postgresConnection = postgres is null ? builder.Configuration.GetConnectionString("Postgres")!
    : $"Host={postgres.EndPoint.Address};Port={postgres.EndPoint.Port};Username=postgres;Password={postgresPassword};Database=postgres";

builder.Services.AddSingleton<IConnectionMultiplexer>(await ConnectionMultiplexer.ConnectAsync(redisConnection));
builder.Services.AddSingleton(NpgsqlDataSource.Create(postgresConnection));

var app = builder.Build();

// Stop the guests' servers (SIGTERM, as docker stop) when the app stops.
app.Lifetime.ApplicationStopped.Register(() =>
{
    if (redis is not null) redis.DisposeAsync().AsTask().GetAwaiter().GetResult();
    if (postgres is not null) postgres.DisposeAsync().AsTask().GetAwaiter().GetResult();
});

var db = app.Services.GetRequiredService<NpgsqlDataSource>();
// A server from a connection string may still be starting (cslinux -p takes connections on the
// host before the guest's port listens), so try for a minute.
for (int attempt = 1; ; attempt++)
{
    try
    {
        await using var create = db.CreateCommand("""
            CREATE TABLE IF NOT EXISTS notes (
                id serial PRIMARY KEY,
                text text NOT NULL,
                created timestamptz NOT NULL DEFAULT now())
            """);
        await create.ExecuteNonQueryAsync();
        break;
    }
    catch (NpgsqlException e) when (attempt < 60)
    {
        log.LogInformation("waiting for PostgreSQL: {Message}", e.Message);
        await Task.Delay(1000);
    }
}

const string NotesKey = "notes:latest";

// The latest notes, from Redis when they are there (cache-aside, 30 s), else from PostgreSQL.
async Task<(Note[] Notes, string Source)> LatestNotesAsync(IConnectionMultiplexer cache)
{
    var r = cache.GetDatabase();
    if (await r.StringGetAsync(NotesKey) is { HasValue: true } cached)
        return (JsonSerializer.Deserialize(cached.ToString(), NotesJson.Default.NoteArray)!, "redis");
    var notes = new List<Note>();
    await using (var query = db.CreateCommand("SELECT id, text, created FROM notes ORDER BY id DESC LIMIT 20"))
    await using (var reader = await query.ExecuteReaderAsync())
    {
        while (await reader.ReadAsync()) notes.Add(new Note(reader.GetInt32(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
    }
    var result = notes.ToArray();
    await r.StringSetAsync(NotesKey, JsonSerializer.Serialize(result, NotesJson.Default.NoteArray), TimeSpan.FromSeconds(30));
    return (result, "postgres");
}

app.MapGet("/", async (IConnectionMultiplexer cache) =>
{
    long visits = await cache.GetDatabase().StringIncrementAsync("visits");
    var (notes, source) = await LatestNotesAsync(cache);
    var items = string.Concat(notes.Select(n => $"<li>{WebUtility.HtmlEncode(n.Text)} <small>({n.Created:u})</small></li>"));
    return Results.Content($$"""
        <!DOCTYPE html>
        <html><head><meta charset="utf-8"><title>cs-linux: Redis and PostgreSQL</title>
        <style>body{font-family:system-ui,sans-serif;max-width:40rem;margin:2rem auto} small,footer{color:#666}</style></head>
        <body>
        <h1>Notes</h1>
        <p>Visits (Redis <code>INCR</code>): <b>{{visits}}</b></p>
        <form method="post" action="/notes"><input name="text" placeholder="a note" required autofocus> <button>Add</button></form>
        <p><small>The list below came from {{source}}.</small></p>
        <ul>{{items}}</ul>
        <footer>{{Describe("Redis", redis)}}<br>{{Describe("PostgreSQL", postgres)}}</footer>
        </body></html>
        """, "text/html");
});

app.MapPost("/notes", async (HttpRequest request, IConnectionMultiplexer cache) =>
{
    var form = await request.ReadFormAsync();
    if (form["text"].ToString() is { Length: > 0 } text)
    {
        await using var insert = db.CreateCommand("INSERT INTO notes (text) VALUES ($1)");
        insert.Parameters.Add(new NpgsqlParameter { Value = text });
        await insert.ExecuteNonQueryAsync();
        await cache.GetDatabase().KeyDeleteAsync(NotesKey);
    }
    return Results.Redirect("/");
});

app.MapGet("/api/notes", async (IConnectionMultiplexer cache) =>
{
    var (notes, source) = await LatestNotesAsync(cache);
    return Results.Ok(new NotesResponse(source, notes));
});

var postgresSettings = new NpgsqlConnectionStringBuilder(postgresConnection);
string postgresEndPoint = $"{postgresSettings.Host}:{postgresSettings.Port}";

app.MapGet("/api/guests", async (IConnectionMultiplexer cache) =>
{
    // The version the server told the client when it connected.
    string redisVersion = cache.GetServer(cache.GetEndPoints()[0]).Version.ToString();
    await using var version = db.CreateCommand("SELECT version()");
    string postgresVersion = (string)(await version.ExecuteScalarAsync())!;
    return Results.Ok(new[]
    {
        new GuestInfo("redis", redis?.Options.Image, cache.GetEndPoints()[0].ToString()!, redis?.Startup.TotalMilliseconds, redisVersion),
        new GuestInfo("postgres", postgres?.Options.Image, postgresEndPoint, postgres?.Startup.TotalMilliseconds, postgresVersion),
    });
});

app.Run();

static string Describe(string what, GuestServer? guest) => guest is null
    ? $"{what}: from the connection string"
    : $"{what}: {WebUtility.HtmlEncode(guest.Options.Image)} in cs-linux, at {guest.EndPoint}, started in {guest.Startup.TotalSeconds:F1} s";

public sealed record Note(int Id, string Text, DateTimeOffset Created);

public sealed record NotesResponse(string Source, Note[] Notes);

public sealed record GuestInfo(string Name, string? Image, string EndPoint, double? StartupMs, string Version);

[System.Text.Json.Serialization.JsonSerializable(typeof(Note[]))]
internal sealed partial class NotesJson : System.Text.Json.Serialization.JsonSerializerContext;
