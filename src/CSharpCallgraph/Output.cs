using System.Text.Json;
using System.Text.Json.Serialization;

namespace CSharpCallgraph;

/// <summary>Top-level JSON document. Field names match Scout's ts-callgraph contract.</summary>
public sealed class CallgraphOutput
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")] public int Version { get; init; } = CurrentVersion;
    [JsonPropertyName("tool")] public string Tool { get; init; } = "csharp-callgraph";
    [JsonPropertyName("solution")] public string? Solution { get; init; }
    [JsonPropertyName("symbols")] public List<OutputSymbol> Symbols { get; init; } = [];
    [JsonPropertyName("edges")] public List<OutputEdge> Edges { get; init; } = [];
    [JsonPropertyName("diagnostics")] public List<OutputDiagnostic> Diagnostics { get; init; } = [];

    public string ToJson(bool indented = false) => JsonSerializer.Serialize(this, new JsonSerializerOptions
    {
        WriteIndented = indented,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}

public sealed class OutputSymbol
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("package")] public required string Package { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("signature")] public required string Signature { get; init; }
    [JsonPropertyName("docstring")] public string Docstring { get; init; } = "";
    [JsonPropertyName("file")] public required string File { get; init; }
    [JsonPropertyName("line_start")] public int LineStart { get; init; }
    [JsonPropertyName("line_end")] public int LineEnd { get; init; }
    [JsonPropertyName("body")] public string Body { get; init; } = "";

    [JsonPropertyName("project")] public string? Project { get; init; }
    [JsonPropertyName("generated")] public bool Generated { get; init; }
    [JsonPropertyName("test")] public bool Test { get; init; }
}

public sealed record OutputEdge(
    [property: JsonPropertyName("from_id")] string FromId,
    [property: JsonPropertyName("to_id")] string ToId,
    [property: JsonPropertyName("kind")] string Kind);

public sealed record OutputDiagnostic(
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("project")] string? Project,
    [property: JsonPropertyName("message")] string Message);

public static class EdgeKinds
{
    public const string Calls = "calls";
    public const string Implements = "implements";
    public const string Inherits = "inherits";
    public const string Overrides = "overrides";
    public const string UsesType = "uses_type";
    public const string DiBinds = "di_binds";
    public const string Publishes = "publishes";
    public const string SendsTo = "sends_to";
    public const string TriggeredBy = "triggered_by";
    public const string Handles = "handles";
}
