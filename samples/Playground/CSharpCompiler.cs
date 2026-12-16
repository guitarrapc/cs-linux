using System.Collections.Immutable;
using System.Reflection.Metadata;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Playground;

/// <summary>A compiler diagnostic, with its position for the editor (1-based).</summary>
public sealed record Diagnostic(string Id, string Severity, string Message, int Line, int Column, int EndLine, int EndColumn);

/// <summary>What a compilation gave: an assembly, or the reasons there is none.</summary>
public sealed record CompileResult(byte[]? Assembly, IReadOnlyList<Diagnostic> Diagnostics, TimeSpan Elapsed)
{
    public bool Success => Assembly is not null;
}

/// <summary>
/// Compiles C# on the host with Roslyn, against the reference set of the host's own runtime (the
/// guest runs the same major version), and shows what it made as IL or as decompiled C#.
/// </summary>
public sealed class CSharpCompiler
{
    private readonly ImmutableArray<MetadataReference> _references;
    private readonly string _frameworkDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;

    public CSharpCompiler()
    {
        // The shared framework's own assemblies. The playground runs on the same major version of
        // .NET as the guest's image, so what compiles here binds there.
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        _references = [.. tpa
            .Where(p => Path.GetDirectoryName(p) == _frameworkDirectory)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
    }

    /// <summary>The language version the playground compiles with.</summary>
    public static Microsoft.CodeAnalysis.CSharp.LanguageVersion LanguageVersion => Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview;

    public CompileResult Compile(string source, bool release, string assemblyName = "Program")
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var parse = new CSharpParseOptions(LanguageVersion);
        var tree = CSharpSyntaxTree.ParseText(source, parse, path: "Program.cs");
        // The usings a new console project has.
        var usings = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.IO;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Threading;
            global using System.Threading.Tasks;
            """, parse, path: "GlobalUsings.cs");
        var options = new CSharpCompilationOptions(OutputKind.ConsoleApplication,
            optimizationLevel: release ? OptimizationLevel.Release : OptimizationLevel.Debug,
            allowUnsafe: true,
            nullableContextOptions: NullableContextOptions.Enable,
            concurrentBuild: false);
        var compilation = CSharpCompilation.Create(assemblyName, [tree, usings], _references, options);
        using var pe = new MemoryStream();
        EmitResult emit = compilation.Emit(pe);
        var diagnostics = emit.Diagnostics
            .Where(d => d.Severity >= DiagnosticSeverity.Warning && d.Location.SourceTree == tree)
            .OrderBy(d => d.Location.SourceSpan.Start)
            .Select(ToDiagnostic)
            .ToList();
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        return new CompileResult(emit.Success ? pe.ToArray() : null, diagnostics, elapsed);
    }

    private static Diagnostic ToDiagnostic(Microsoft.CodeAnalysis.Diagnostic d)
    {
        var span = d.Location.GetLineSpan();
        return new Diagnostic(d.Id, d.Severity.ToString().ToLowerInvariant(), d.GetMessage(),
            span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1);
    }

    /// <summary>The assembly's IL, as ildasm would list it.</summary>
    public string Disassemble(byte[] assembly)
    {
        using var module = new PEFile("Program.dll", new MemoryStream(assembly));
        var output = new PlainTextOutput();
        var disassembler = new ReflectionDisassembler(output, CancellationToken.None)
        {
            DetectControlStructure = true,
            ShowSequencePoints = false,
        };
        // Only the program's own types: the assembly and module headers are noise here.
        foreach (var handle in module.Metadata.TypeDefinitions)
        {
            var type = module.Metadata.GetTypeDefinition(handle);
            if (!type.GetDeclaringType().IsNil) continue; // nested types come with their outer type
            if (module.Metadata.GetString(type.Name) == "<Module>") continue;
            disassembler.DisassembleType(module, handle);
            output.WriteLine();
        }
        return output.ToString();
    }

    /// <summary>
    /// The assembly decompiled back to C#. Lowered is the compiler's view: the C# 1 form, with
    /// lambdas, iterators, async methods, pattern matching and the like spelled out as the
    /// compiler rewrote them.
    /// </summary>
    public string Decompile(byte[] assembly, bool lowered)
    {
        using var module = new PEFile("Program.dll", new MemoryStream(assembly));
        var resolver = new UniversalAssemblyResolver(null, false, module.DetectTargetFrameworkId());
        resolver.AddSearchDirectory(_frameworkDirectory);
        var settings = lowered
            ? new DecompilerSettings(ICSharpCode.Decompiler.CSharp.LanguageVersion.CSharp1)
            : new DecompilerSettings(ICSharpCode.Decompiler.CSharp.LanguageVersion.Latest);
        settings.ShowXmlDocumentation = false;
        settings.ThrowOnAssemblyResolveErrors = false;
        var decompiler = new CSharpDecompiler(module, resolver, settings);
        var types = module.Metadata.TypeDefinitions
            .Where(h => module.Metadata.GetTypeDefinition(h).GetDeclaringType().IsNil)
            .Where(h => module.Metadata.GetString(module.Metadata.GetTypeDefinition(h).Name) != "<Module>")
            .ToList();
        return types.Count == 0 ? "" : decompiler.DecompileTypesAsString(types);
    }

    /// <summary>The names of the assembly's types as the JIT names them (Namespace.Outer+Nested), without &lt;Module&gt;.</summary>
    public static HashSet<string> TypeNames(byte[] assembly)
    {
        using var module = new PEFile("Program.dll", new MemoryStream(assembly));
        var md = module.Metadata;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            string name = md.GetString(type.Name);
            if (name == "<Module>") continue;
            for (var outer = type.GetDeclaringType(); !outer.IsNil; outer = md.GetTypeDefinition(outer).GetDeclaringType())
            {
                type = md.GetTypeDefinition(outer);
                name = md.GetString(type.Name) + "+" + name;
            }
            string ns = md.GetString(type.Namespace);
            names.Add(ns.Length == 0 ? name : ns + "." + name);
        }
        return names;
    }

    /// <summary>
    /// The listings of DOTNET_JitDisasm for the program's own methods: the runtime lists every
    /// method it compiles, the runner's and the framework's too.
    /// </summary>
    public static string FilterJitListing(string output, HashSet<string> typeNames)
    {
        const string header = "; Assembly listing for method ";
        var kept = new System.Text.StringBuilder();
        foreach (var block in output.Split(header).Skip(1))
        {
            // "Program+<>c:<<Main>$>b__0_0(int):int:this (FullOpts)": the type is before the last
            // ':' that precedes the parameter list; generic instantiations add [...].
            int paren = block.IndexOf('(');
            string signature = paren < 0 ? block : block[..paren];
            int colon = signature.LastIndexOf(':');
            if (colon < 0) continue;
            string type = signature[..colon];
            int generic = type.IndexOf('[');
            if (generic >= 0) type = type[..generic];
            if (!typeNames.Contains(type)) continue;
            kept.Append(header).Append(block.TrimEnd()).Append("\n\n");
        }
        return kept.Length == 0 ? "; no method of the program was compiled" : kept.ToString().TrimEnd() + "\n";
    }
}
