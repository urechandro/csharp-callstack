using System.Text.Json;

namespace CSharpCallgraph;

/// <summary>
/// Codebase-specific conventions, read from csharp-callgraph.json. Type and member names are
/// fully qualified without generic arguments, e.g. "MyApp.Messaging.IMessageSender.SendMessageAsync".
/// Generic interfaces may be written in metadata form ("IMessageHandler`1") or plain ("IMessageHandler").
/// </summary>
public sealed class CallgraphConfig
{
    public MessagingConfig Messaging { get; set; } = new();

    /// <summary>Generic or typeof-based registration methods that produce di_binds edges.</summary>
    public List<string> DiMethods { get; set; } =
    [
        "AddScoped", "AddSingleton", "AddTransient",
        "TryAddScoped", "TryAddSingleton", "TryAddTransient",
        "AddKeyedScoped", "AddKeyedSingleton", "AddKeyedTransient",
    ];

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static CallgraphConfig Load(string path) =>
        JsonSerializer.Deserialize<CallgraphConfig>(File.ReadAllText(path), JsonOptions)
        ?? throw new InvalidDataException($"{path}: empty config");
}

public sealed class MessagingConfig
{
    public List<PublishPattern> Publish { get; set; } = [];
    public List<HandlePattern> Handle { get; set; } = [];
    public List<TriggerPattern> Trigger { get; set; } = [];
}

/// <summary>
/// A send call. Argument indexes are parameter ordinals, so named arguments resolve correctly.
/// Use <see cref="Queue"/> instead of <see cref="QueueArg"/> when the method implies its queue
/// (e.g. SendAlertMessageAsync always targets AlertMessageQueueName).
/// </summary>
public sealed class PublishPattern
{
    public string Method { get; set; } = "";
    public int? QueueArg { get; set; }
    public string? Queue { get; set; }
    public int MessageArg { get; set; }
}

/// <summary>A generic handler interface whose type argument is the handled message.</summary>
public sealed class HandlePattern
{
    public string Interface { get; set; } = "";
    public int MessageTypeArg { get; set; }
}

/// <summary>An attribute on a function or its parameter that binds it to a queue.</summary>
public sealed class TriggerPattern
{
    public string Attribute { get; set; } = "";
    public int QueueArg { get; set; }
}
