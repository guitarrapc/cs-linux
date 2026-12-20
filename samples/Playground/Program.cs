using System.Text.Json.Serialization;
using CsLinux;
using Playground;

// A SharpLab-style playground: C# compiled on the host with Roslyn (and shown as IL or decompiled
// C#), Go built on the host for linux/arm64, and both run in cs-linux machines restored from a
// snapshot, one machine per run.
var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 256 * 1024);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, PlaygroundJson.Default);
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter<GuestJit>());
});
var sandboxOptions = new SandboxOptions();
builder.Configuration.GetSection("Playground").Bind(sandboxOptions);
var image = builder.Configuration["Playground:Image"] ?? DotnetSandbox.DefaultImage;
var app = builder.Build();
var log = app.Logger;

var csharp = new CSharpCompiler();
var goCommand = GoCompiler.Find();
var go = goCommand is null ? null : new GoCompiler(goCommand, Path.Combine(Path.GetTempPath(), "pg-gocache"));
var goVersion = go?.Version();
var state = new PlaygroundState();

// The sandboxes get ready in the background: pulling the image and warming the runner take a while.
_ = Task.Run(async () =>
{
    try { state.Dotnet = await DotnetSandbox.CreateAsync(sandboxOptions, csharp, image, disassemble: false, log, app.Lifetime.ApplicationStopping); }
    catch (Exception e) { state.DotnetError = e.Message; log.LogError(e, "the .NET sandbox failed"); return; }
    // The JIT Asm view's sandbox after the one that runs programs: it takes longer to get ready.
    try { state.DotnetAsm = await DotnetSandbox.CreateAsync(sandboxOptions, csharp, image, disassemble: true, log, app.Lifetime.ApplicationStopping); }
    catch (Exception e) { state.DotnetAsmError = e.Message; log.LogError(e, "the .NET JIT asm sandbox failed"); }
});
if (go is not null)
{
    _ = Task.Run(async () =>
    {
        try { state.Go = await GoSandbox.CreateAsync(sandboxOptions, log, app.Lifetime.ApplicationStopping); }
        catch (Exception e) { state.GoError = e.Message; log.LogError(e, "the Go sandbox failed"); }
    });
}
else
{
    state.GoError = "the go command was not found on the host";
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/status", () => new StatusResponse(
    new LanguageStatus(state.Dotnet is not null, state.DotnetError, image),
    new LanguageStatus(state.DotnetAsm is not null, state.DotnetAsmError, image),
    new LanguageStatus(state.Go is not null, state.GoError, goVersion),
    sandboxOptions.Jit, (int)sandboxOptions.Timeout.TotalSeconds));

app.MapGet("/api/sample/{language}", (string language) => language == "go" ? Samples.Go : Samples.CSharp);
app.MapGet("/api/examples/{language}", (string language) => (language == "go" ? Samples.GoExamples : Samples.CSharpExamples)
    .Select(e => new Example(e.Name, e.Code)).ToArray());

app.MapPost("/api/run", async (RunRequest req, CancellationToken ct) =>
{
    CompileResult compiled = req.Language == "go"
        ? go is null ? Unavailable(state.GoError) : await go.BuildAsync(req.Code, ct)
        : csharp.Compile(req.Code, req.Release);
    if (!compiled.Success) return new RunResponse(compiled.Diagnostics, compiled.Elapsed.TotalMilliseconds, null);
    Sandbox? sandbox = req.Language == "go" ? state.Go : state.Dotnet;
    if (sandbox is null)
    {
        string why = (req.Language == "go" ? state.GoError : state.DotnetError) ?? "the sandbox is still starting; try again in a moment";
        return new RunResponse(compiled.Diagnostics, compiled.Elapsed.TotalMilliseconds, new RunOutput("", "", null, why, 0, 0));
    }
    var run = await sandbox.RunAsync(compiled.Assembly!, ct);
    return new RunResponse(compiled.Diagnostics, compiled.Elapsed.TotalMilliseconds,
        new RunOutput(run.Stdout, run.Stderr, run.ExitCode, run.Error, run.Elapsed.TotalMilliseconds, run.Restore.TotalMilliseconds));
});

app.MapPost("/api/view", async (ViewRequest req, CancellationToken ct) =>
{
    if (req.Language == "go")
    {
        if (go is null) return new ViewResponse("", Unavailable(state.GoError).Diagnostics);
        var (text, errors) = await go.AssemblyAsync(req.Code, ct);
        return new ViewResponse(text, errors);
    }
    if (req.View == "syntax") return new ViewResponse(CSharpCompiler.SyntaxTreeText(req.Code), []);
    var compiled = csharp.Compile(req.Code, req.Release);
    if (!compiled.Success) return new ViewResponse("", compiled.Diagnostics);
    if (req.View == "jitasm")
    {
        if (state.DotnetAsm is not { } asm)
            return new ViewResponse("; " + (state.DotnetAsmError ?? state.DotnetError ?? "the JIT asm sandbox is still starting; try again in a moment"), compiled.Diagnostics);
        var run = await asm.RunAsync(compiled.Assembly!, ct);
        string listing = CSharpCompiler.FilterJitListing(run.Stdout, CSharpCompiler.TypeNames(compiled.Assembly!));
        if (run.Error is not null) listing += "\n; " + run.Error;
        if (run.Stderr.Length > 0) listing += "\n; " + run.Stderr.Trim().Replace("\n", "\n; ");
        return new ViewResponse(listing, compiled.Diagnostics);
    }
    string view = req.View switch
    {
        "il" => csharp.Disassemble(compiled.Assembly!),
        "lowered" => csharp.Decompile(compiled.Assembly!, lowered: true),
        _ => csharp.Decompile(compiled.Assembly!, lowered: false),
    };
    return new ViewResponse(view, compiled.Diagnostics);
});

app.MapPost("/api/format", async (RunRequest req, CancellationToken ct) =>
{
    if (req.Language != "go")
    {
        var (formatted, syntaxErrors) = csharp.Format(req.Code);
        return new ViewResponse(formatted, syntaxErrors);
    }
    if (go is null) return new ViewResponse(req.Code, Unavailable(state.GoError).Diagnostics);
    var (text, errors) = await go.FormatAsync(req.Code, ct);
    return new ViewResponse(text, errors);
});

app.Run();

static CompileResult Unavailable(string? why) => new(null, [new Diagnostic("go", "error", why ?? "Go is not available", 1, 1, 1, 1)], TimeSpan.Zero);

sealed class PlaygroundState
{
    public volatile DotnetSandbox? Dotnet, DotnetAsm;
    public volatile GoSandbox? Go;
    public volatile string? DotnetError, DotnetAsmError, GoError;
}

record RunRequest(string Language, string Code, bool Release);
record ViewRequest(string Language, string Code, bool Release, string View);
record RunOutput(string Stdout, string Stderr, int? ExitCode, string? Error, double ElapsedMs, double RestoreMs);
record RunResponse(IReadOnlyList<Diagnostic> Diagnostics, double CompileMs, RunOutput? Run);
record ViewResponse(string Text, IReadOnlyList<Diagnostic> Diagnostics);
record Example(string Name, string Code);
record LanguageStatus(bool Ready, string? Error, string? Detail);
record StatusResponse(LanguageStatus CSharp, LanguageStatus CSharpJitAsm, LanguageStatus Go, GuestJit Jit, int TimeoutSeconds);

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RunRequest))]
[JsonSerializable(typeof(ViewRequest))]
[JsonSerializable(typeof(RunResponse))]
[JsonSerializable(typeof(ViewResponse))]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(Example[]))]
partial class PlaygroundJson : JsonSerializerContext;
