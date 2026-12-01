using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpCallgraph.Tests;

/// <summary>Builds in-memory compilations rooted at a fake /repo directory.</summary>
static class TestCompiler
{
    public const string Root = "/repo";

    // Framework assemblies only: the test host also loads xunit, which would mark every
    // compilation as a test project.
    static readonly MetadataReference[] FrameworkReferences =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Where(p => Path.GetDirectoryName(p) == Path.GetDirectoryName(typeof(object).Assembly.Location))
        .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
        .ToArray();

    const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    public static CSharpCompilation Compile(
        string assemblyName,
        (string Path, string Code)[] files,
        IEnumerable<MetadataReference>? references = null,
        OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Parse);
        var trees = files
            .Append((Path: $"{assemblyName}/obj/GlobalUsings.g.cs", Code: GlobalUsings))
            .Select(f => CSharpSyntaxTree.ParseText(f.Code, parseOptions, path: $"{Root}/{f.Path}"));

        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            FrameworkReferences.Concat(references ?? []),
            new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("test code does not compile:\n" + string.Join("\n", errors));
        return compilation;
    }

    public static CallgraphOutput Analyze(string code, CallgraphConfig? config = null) =>
        Analyze([("App/Code.cs", code)], config);

    public static CallgraphOutput Analyze((string Path, string Code)[] files, CallgraphConfig? config = null)
    {
        var compilation = Compile("App", files);
        return new Analyzer(config ?? new CallgraphConfig(), Root)
            .Analyze([new ProjectInput("App", compilation, Analyzer.IsTestProject(compilation))]);
    }

    public static OutputSymbol Symbol(this CallgraphOutput output, string id) =>
        output.Symbols.SingleOrDefault(s => s.Id == id)
        ?? throw new Xunit.Sdk.XunitException(
            $"no symbol {id}; have:\n  " + string.Join("\n  ", output.Symbols.Select(s => s.Id)));

    public static bool HasEdge(this CallgraphOutput output, string from, string to, string kind) =>
        output.Edges.Contains(new OutputEdge(from, to, kind));

    public static void AssertEdge(this CallgraphOutput output, string from, string to, string kind)
    {
        if (!output.HasEdge(from, to, kind))
            throw new Xunit.Sdk.XunitException(
                $"missing edge {from} -{kind}-> {to}; have:\n  " +
                string.Join("\n  ", output.Edges.Select(e => $"{e.FromId} -{e.Kind}-> {e.ToId}")));
    }
}
