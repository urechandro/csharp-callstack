using System.Diagnostics;
using System.Text.Json;

namespace CSharpCallgraph.Tests;

/// <summary>Restores testdata/Sample once, so MSBuildWorkspace can load it.</summary>
public sealed class SampleSolutionFixture
{
    public string RepoRoot { get; }
    public string SolutionPath { get; }

    public SampleSolutionFixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "csharp-callgraph.slnx")))
            dir = dir.Parent;
        RepoRoot = dir?.FullName ?? throw new InvalidOperationException("repository root not found");
        SolutionPath = Path.Combine(RepoRoot, "testdata", "Sample", "Sample.sln");

        using var restore = Process.Start(new ProcessStartInfo("dotnet", ["restore", SolutionPath])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stderr = restore.StandardError.ReadToEndAsync();
        restore.StandardOutput.ReadToEnd();
        restore.WaitForExit();
        if (restore.ExitCode != 0)
            throw new InvalidOperationException($"dotnet restore failed: {stderr.Result}");
    }
}

public class CliTests(SampleSolutionFixture sample) : IClassFixture<SampleSolutionFixture>
{
    async Task<(int Exit, string Stdout, string Stderr)> Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Cli.RunAsync(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task SampleSolution_ProducesTheMessageChain()
    {
        var (exit, stdout, stderr) = await Run("--solution", sample.SolutionPath);

        Assert.True(exit == 0, stderr);
        var output = JsonSerializer.Deserialize<CallgraphOutput>(stdout)!;
        Assert.Equal("Sample.sln", output.Solution);
        Assert.Empty(output.Diagnostics);

        output.AssertEdge("Sample.App.Orders.OrderService.CompleteAsync", "Sample.App.Orders.IOrderProvider.GetOrderAsync", EdgeKinds.Calls);
        output.AssertEdge("Sample.App.Orders.OrderService.CompleteAsync", "Sample.App.Orders.OrderCompletedMessage", EdgeKinds.Publishes);
        output.AssertEdge("Sample.App.Orders.OrderService.CompleteAsync", "queue:OrderQueueName", EdgeKinds.SendsTo);
        output.AssertEdge("Sample.App.Orders.OrderFunctions.Run", "queue:OrderQueueName", EdgeKinds.TriggeredBy);
        output.AssertEdge("Sample.App.Orders.OrderCompletedHandler.HandleAsync", "Sample.App.Orders.OrderCompletedMessage", EdgeKinds.Handles);
        output.AssertEdge("Sample.App.Orders.IOrderProvider", "Sample.App.Orders.OrderProvider", EdgeKinds.DiBinds);
        output.AssertEdge("Sample.Messaging.IMessageHandler<TMessage>", "Sample.App.Orders.OrderCompletedHandler", EdgeKinds.DiBinds);

        var provider = output.Symbol("Sample.App.Orders.IOrderProvider");
        Assert.Equal("Reads orders from storage. Implemented by OrderProvider.", provider.Docstring);
        Assert.Equal("Sample.App", provider.Project);
        Assert.True(output.Symbol("Sample.App.Reports.Report.Render").Generated);
    }

    [Fact]
    public async Task Output_UsesScoutFieldNames()
    {
        var (_, stdout, _) = await Run("--solution", sample.SolutionPath);
        using var doc = JsonDocument.Parse(stdout);

        var symbolKeys = doc.RootElement.GetProperty("symbols")[0].EnumerateObject().Select(p => p.Name);
        Assert.Equal(
            ["id", "package", "name", "kind", "signature", "docstring", "file", "line_start", "line_end", "body", "project", "generated", "test"],
            symbolKeys);
        var edgeKeys = doc.RootElement.GetProperty("edges")[0].EnumerateObject().Select(p => p.Name);
        Assert.Equal(["from_id", "to_id", "kind"], edgeKeys);
    }

    [Fact]
    public async Task Output_IsDeterministic()
    {
        var first = await Run("--solution", sample.SolutionPath);
        var second = await Run("--solution", sample.SolutionPath);

        Assert.Equal(first.Stdout, second.Stdout);
    }

    [Fact]
    public async Task Exclude_SkipsProjects()
    {
        var (_, stdout, _) = await Run("--solution", sample.SolutionPath, "--exclude", "Messaging");
        var output = JsonSerializer.Deserialize<CallgraphOutput>(stdout)!;

        Assert.DoesNotContain(output.Symbols, s => s.Project == "Sample.Messaging");
        Assert.Contains(output.Symbols, s => s.Project == "Sample.App");
    }

    [Fact]
    public async Task OutputFlag_WritesFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"csharp-callgraph-{Guid.NewGuid():N}.json");
        try
        {
            var (exit, stdout, _) = await Run("--solution", sample.SolutionPath, "--output", path);

            Assert.Equal(0, exit);
            Assert.Equal("", stdout);
            Assert.NotEmpty(JsonSerializer.Deserialize<CallgraphOutput>(File.ReadAllText(path))!.Symbols);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData]
    [InlineData("--solution")]
    [InlineData("--solution", "x.sln", "--bogus")]
    [InlineData("--solution", "x.sln", "--property", "novalue")]
    public async Task BadArguments_ExitWithUsage(params string[] args)
    {
        var (exit, _, stderr) = await Run(args);

        Assert.Equal(2, exit);
        Assert.Contains("usage:", stderr);
    }

    [Fact]
    public async Task Property_IsPassedToMSBuild()
    {
        // An unknown TargetFramework override makes the projects fail to evaluate, proving the property arrived.
        var (exit, stdout, _) = await Run("--solution", sample.SolutionPath, "--property", "TargetFramework=net0.0");
        var output = JsonSerializer.Deserialize<CallgraphOutput>(stdout)!;

        Assert.Equal(0, exit);
        Assert.Contains(output.Diagnostics, d => d.Level == "warning");
    }

    [Fact]
    public async Task MissingSolution_ExitsWithError()
    {
        var (exit, _, stderr) = await Run("--solution", "/nonexistent/Nope.sln");

        Assert.Equal(2, exit);
        Assert.Contains("does not exist", stderr);
    }
}
