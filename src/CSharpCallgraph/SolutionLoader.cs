using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace CSharpCallgraph;

public static class SolutionLoader
{
    public sealed record Result(IReadOnlyList<ProjectInput> Projects, IReadOnlyList<OutputDiagnostic> Diagnostics);

    /// <summary>Loads a .sln, .slnx or .csproj. Projects must be restored first.</summary>
    public static async Task<Result> LoadAsync(
        string path,
        IReadOnlyCollection<string> exclude,
        IReadOnlyDictionary<string, string> properties,
        TextWriter log,
        CancellationToken cancellationToken = default)
    {
        var diagnostics = new List<OutputDiagnostic>();
        using var workspace = MSBuildWorkspace.Create(properties.ToDictionary());
        // MSBuild warnings arrive here too; only failures affect the index.
        workspace.RegisterWorkspaceFailedHandler(e =>
            diagnostics.Add(new(e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure ? "warning" : "info", null, e.Diagnostic.Message)));

        var extension = Path.GetExtension(path).ToLowerInvariant();
        var solution = extension is ".sln" or ".slnx"
            ? await workspace.OpenSolutionAsync(path, cancellationToken: cancellationToken)
            : (await workspace.OpenProjectAsync(path, cancellationToken: cancellationToken)).Solution;

        var selected = new List<ProjectId>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;
            var name = ProjectName(project);
            if (exclude.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase)))
                continue;
            // Multi-targeted projects load once per target framework; the first one is enough.
            if (!seenFiles.Add(project.FilePath ?? project.Name))
                continue;

            // Without Parse mode, doc comments are not attached to symbols unless the
            // project happens to set GenerateDocumentationFile.
            if (project.ParseOptions is CSharpParseOptions parseOptions)
                solution = solution.WithProjectParseOptions(project.Id, parseOptions.WithDocumentationMode(DocumentationMode.Parse));
            selected.Add(project.Id);
        }

        var inputs = new List<ProjectInput>();
        foreach (var id in selected)
        {
            var project = solution.GetProject(id)!;
            var name = ProjectName(project);
            log.WriteLine($"csharp-callgraph: compiling {name}");
            var compilation = await project.GetCompilationAsync(cancellationToken);
            if (compilation is null)
            {
                diagnostics.Add(new("warning", name, "no compilation produced; project skipped"));
                continue;
            }
            inputs.Add(new ProjectInput(name, compilation, Analyzer.IsTestProject(compilation)));
        }

        return new Result(inputs, diagnostics);
    }

    static string ProjectName(Project project) =>
        project.FilePath is { } file ? Path.GetFileNameWithoutExtension(file) : project.Name;
}
