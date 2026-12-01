namespace CSharpCallgraph;

public static class Cli
{
    public const string ConfigFileName = "csharp-callgraph.json";

    const string Usage = """
        usage: csharp-callgraph --solution <path.sln|path.slnx|path.csproj> [options]

          --solution <path>   solution or project to analyze (restore it first)
          --root <dir>        only index files under this directory (default: the solution's directory)
          --exclude <a,b>     skip projects whose name contains any of these substrings
          --property <k=v>    MSBuild global property, repeatable (e.g. EnableWindowsTargeting=true)
          --config <file>     conventions file (default: <root>/csharp-callgraph.json if present)
          --output <file>     write JSON here instead of stdout
          --indent            pretty-print the JSON
        """;

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException e)
        {
            stderr.WriteLine($"csharp-callgraph: {e.Message}");
            stderr.WriteLine(Usage);
            return 2;
        }
        if (options.Help)
        {
            stdout.WriteLine(Usage);
            return 0;
        }

        var solutionPath = Path.GetFullPath(options.Solution!);
        if (!File.Exists(solutionPath))
        {
            stderr.WriteLine($"csharp-callgraph: {solutionPath} does not exist");
            return 2;
        }
        var root = Path.GetFullPath(options.Root ?? Path.GetDirectoryName(solutionPath)!);

        CallgraphConfig config;
        try
        {
            config = LoadConfig(options.Config, root);
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidDataException)
        {
            stderr.WriteLine($"csharp-callgraph: config: {e.Message}");
            return 2;
        }

        SolutionLoader.Result loaded;
        try
        {
            loaded = await SolutionLoader.LoadAsync(solutionPath, options.Exclude, options.Properties, stderr);
        }
        catch (Exception e)
        {
            stderr.WriteLine($"csharp-callgraph: failed to load {solutionPath}: {e.Message}");
            return 1;
        }

        var output = new Analyzer(config, root).Analyze(loaded.Projects, Path.GetFileName(solutionPath), loaded.Diagnostics);
        stderr.WriteLine($"csharp-callgraph: {loaded.Projects.Count} projects, {output.Symbols.Count} symbols, " +
                         $"{output.Edges.Count} edges, {output.Diagnostics.Count} diagnostics");

        var json = output.ToJson(options.Indent);
        if (options.Output is { } outputPath)
            await File.WriteAllTextAsync(outputPath, json);
        else
            await stdout.WriteLineAsync(json);
        return 0;
    }

    static CallgraphConfig LoadConfig(string? explicitPath, string root)
    {
        if (explicitPath is not null)
            return CallgraphConfig.Load(explicitPath);
        var defaultPath = Path.Combine(root, ConfigFileName);
        return File.Exists(defaultPath) ? CallgraphConfig.Load(defaultPath) : new CallgraphConfig();
    }

    sealed class Options
    {
        public string? Solution { get; private set; }
        public string? Root { get; private set; }
        public string? Config { get; private set; }
        public string? Output { get; private set; }
        public List<string> Exclude { get; } = [];
        public Dictionary<string, string> Properties { get; } = [];
        public bool Indent { get; private set; }
        public bool Help { get; private set; }

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i])
                {
                    case "--solution": options.Solution = Value(); break;
                    case "--root": options.Root = Value(); break;
                    case "--config": options.Config = Value(); break;
                    case "--output": options.Output = Value(); break;
                    case "--exclude":
                        options.Exclude.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        break;
                    case "--property":
                        var property = Value().Split('=', 2);
                        if (property is not [{ Length: > 0 } key, var value])
                            throw new ArgumentException("--property expects key=value");
                        options.Properties[key] = value;
                        break;
                    case "--indent": options.Indent = true; break;
                    case "-h" or "--help": options.Help = true; break;
                    default: throw new ArgumentException($"unknown argument {args[i]}");
                }
            }
            if (!options.Help && options.Solution is null)
                throw new ArgumentException("--solution is required");
            return options;
        }
    }
}
