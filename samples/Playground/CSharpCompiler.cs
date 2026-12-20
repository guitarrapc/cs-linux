using System.Collections.Immutable;
using System.Reflection.Metadata;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Formatting;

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
            global using static __Playground.Inspector;
            """, parse, path: "GlobalUsings.cs");
        var inspector = CSharpSyntaxTree.ParseText(InspectorSource, parse, path: "Inspector.cs");
        var options = new CSharpCompilationOptions(OutputKind.ConsoleApplication,
            optimizationLevel: release ? OptimizationLevel.Release : OptimizationLevel.Debug,
            allowUnsafe: true,
            nullableContextOptions: NullableContextOptions.Enable,
            concurrentBuild: false);
        var compilation = CSharpCompilation.Create(assemblyName, [tree, usings, inspector], _references, options);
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
            if (IsPlaygroundType(module.Metadata, type)) continue;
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
            .Where(h => !IsPlaygroundType(module.Metadata, module.Metadata.GetTypeDefinition(h)))
            .ToList();
        return types.Count == 0 ? "" : decompiler.DecompileTypesAsString(types);
    }

    /// <summary>&lt;Module&gt; and the playground's own helpers (Dump, Inspect): not the program's.</summary>
    private static bool IsPlaygroundType(MetadataReader md, TypeDefinition type)
    {
        var outer = type;
        while (!outer.GetDeclaringType().IsNil) outer = md.GetTypeDefinition(outer.GetDeclaringType());
        return md.GetString(type.Name) == "<Module>" || md.GetString(outer.Namespace) == HelperNamespace;
    }

    private const string HelperNamespace = "__Playground";

    /// <summary>
    /// Dump() and Inspect(), as SharpLab has them: they write a value to the standard output in a
    /// frame the page shows as a box (RS title US type US text RS). They run in the guest.
    /// </summary>
    private const string InspectorSource = """
        namespace __Playground
        {
            public static class Inspector
            {
                /// <summary>Shows the value in the output, and returns it.</summary>
                public static T Dump<T>(this T value, string? title = null) { Write(title, typeof(T), value); return value; }

                /// <summary>Shows the value in the output.</summary>
                public static void Inspect(object? value, string? title = null) => Write(title, value?.GetType() ?? typeof(object), value);

                private static void Write(string? title, System.Type declared, object? value)
                {
                    var type = value?.GetType() ?? declared;
                    string text;
                    try { text = Format(value, 0); }
                    catch (System.Exception e) { text = "(" + e.GetType().Name + ": " + e.Message + ")"; }
                    string name = Name(type);
                    if (value is System.Collections.ICollection c) name += " (" + c.Count + (c.Count == 1 ? " item)" : " items)");
                    System.Console.Out.Write("\u001e" + Clean(title ?? "") + "\u001f" + Clean(name) + "\u001f" + Clean(text) + "\u001e\n");
                }

                private static string Clean(string s) => s.Replace('\u001e', ' ').Replace('\u001f', ' ');

                private static string Format(object? value, int depth)
                {
                    if (value is null) return "null";
                    if (value is string s) return depth == 0 ? s : "\"" + s + "\"";
                    if (value is char ch) return "'" + ch + "'";
                    if (value is bool b) return b ? "true" : "false";
                    var type = value.GetType();
                    if (type.IsPrimitive || type.IsEnum || value is decimal || value is System.DateTime || value is System.DateTimeOffset || value is System.TimeSpan || value is System.Guid)
                        return System.Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                    if (value is System.Collections.IEnumerable items && depth < 2)
                    {
                        var parts = new System.Collections.Generic.List<string>();
                        foreach (var item in items)
                        {
                            if (parts.Count == 100) { parts.Add("…"); break; }
                            parts.Add(Format(item, depth + 1));
                        }
                        return depth == 0 ? string.Join("\n", parts) : "[" + string.Join(", ", parts) + "]";
                    }
                    string? own = value.ToString();
                    if (own != type.ToString() || depth >= 2) return own ?? "";
                    // No ToString of its own: its public properties and fields.
                    var members = new System.Collections.Generic.List<string>();
                    foreach (var p in type.GetProperties())
                        if (p.GetIndexParameters().Length == 0 && p.CanRead) members.Add(p.Name + " = " + Format(p.GetValue(value), depth + 1));
                    foreach (var f in type.GetFields())
                        if (!f.IsStatic) members.Add(f.Name + " = " + Format(f.GetValue(value), depth + 1));
                    return members.Count == 0 ? Name(type) : depth == 0 ? string.Join("\n", members) : "{ " + string.Join(", ", members) + " }";
                }

                private static string Name(System.Type type)
                {
                    if (type.IsArray) return Name(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
                    var nullable = System.Nullable.GetUnderlyingType(type);
                    if (nullable is not null) return Name(nullable) + "?";
                    if (type.Name.StartsWith("<>f__AnonymousType", System.StringComparison.Ordinal)) return "anonymous type";
                    string? keyword = System.Type.GetTypeCode(type) switch
                    {
                        System.TypeCode.Boolean => "bool", System.TypeCode.Char => "char", System.TypeCode.SByte => "sbyte", System.TypeCode.Byte => "byte",
                        System.TypeCode.Int16 => "short", System.TypeCode.UInt16 => "ushort", System.TypeCode.Int32 => "int", System.TypeCode.UInt32 => "uint",
                        System.TypeCode.Int64 => "long", System.TypeCode.UInt64 => "ulong", System.TypeCode.Single => "float", System.TypeCode.Double => "double",
                        System.TypeCode.Decimal => "decimal", System.TypeCode.String => "string", _ => null,
                    };
                    if (keyword is not null && !type.IsEnum) return keyword;
                    if (type == typeof(object)) return "object";
                    if (!type.IsGenericType) return type.Name;
                    string name = type.Name;
                    int tick = name.IndexOf('`');
                    if (tick >= 0) name = name[..tick];
                    var args = new System.Collections.Generic.List<string>();
                    foreach (var a in type.GetGenericArguments()) args.Add(Name(a));
                    return name + "<" + string.Join(", ", args) + ">";
                }
            }
        }
        """;

    /// <summary>The program as Roslyn's formatter lays it out, or the syntax errors that keep it from formatting.</summary>
    public (string Text, IReadOnlyList<Diagnostic> Errors) Format(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion), path: "Program.cs");
        var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(ToDiagnostic).ToList();
        if (errors.Count > 0) return (source, errors);
        using var workspace = new AdhocWorkspace();
        var options = workspace.Options.WithChangedOption(FormattingOptions.NewLine, LanguageNames.CSharp, "\n");
        var formatted = Formatter.Format(tree.GetRoot(), workspace, options).ToFullString();
        return (formatted, []);
    }

    /// <summary>The program's syntax tree as Roslyn parsed it: nodes, tokens and their spans.</summary>
    public static string SyntaxTreeText(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion), path: "Program.cs");
        var sb = new System.Text.StringBuilder();
        void Walk(SyntaxNodeOrToken item, int depth)
        {
            sb.Append(' ', depth * 2);
            var span = item.Span;
            if (item.IsNode)
            {
                sb.Append(item.Kind()).Append(" [").Append(span.Start).Append("..").Append(span.End).Append(")\n");
                foreach (var child in item.ChildNodesAndTokens()) Walk(child, depth + 1);
            }
            else
            {
                var token = item.AsToken();
                sb.Append(token.Kind()).Append(" [").Append(span.Start).Append("..").Append(span.End).Append(')');
                if (token.Text.Length > 0) sb.Append(' ').Append(System.Text.Json.JsonSerializer.Serialize(token.Text, PlaygroundStrings.Default.String));
                sb.Append('\n');
            }
        }
        Walk(tree.GetRoot(), 0);
        return sb.ToString();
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
            if (IsPlaygroundType(md, type)) continue;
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

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class PlaygroundStrings : System.Text.Json.Serialization.JsonSerializerContext;
