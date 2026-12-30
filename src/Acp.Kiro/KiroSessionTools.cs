using System.Text.Json;
using System.Text.Json.Nodes;
using Acp.Protocol;

namespace Acp.Kiro;

public enum KiroSessionTool { Awareness, Messaging, Local, Cloud, Conductor }

/// <summary>Null means unspecified in a request or unreported in a snapshot. Off is explicit false.</summary>
public sealed record KiroSessionTools(bool? Awareness = null, bool? Messaging = null, bool? Local = null,
    bool? Cloud = null, bool? Conductor = null)
{
    public bool? this[KiroSessionTool tool] => tool switch
    {
        KiroSessionTool.Awareness => Awareness,
        KiroSessionTool.Messaging => Messaging,
        KiroSessionTool.Local => Local,
        KiroSessionTool.Cloud => Cloud,
        KiroSessionTool.Conductor => Conductor,
        _ => throw new ArgumentOutOfRangeException(nameof(tool))
    };

    internal JsonElement Metadata()
    {
        var tools = new JsonObject();
        foreach (var tool in Enum.GetValues<KiroSessionTool>())
            if (this[tool] is bool enabled)
                tools[tool.ToString().ToLowerInvariant()] = new JsonObject { ["enabled"] = enabled };
        var settings = new JsonObject { ["sessionTools"] = tools };
        var meta = new JsonObject { ["kiro"] = new JsonObject { ["settings"] = settings } };
        return JsonElement.Parse(meta.ToJsonString());
    }

    internal static KiroSessionTools FromSettings(JsonElement tools, KiroSessionTools? prior = null)
    {
        if (tools.ValueKind == JsonValueKind.Undefined) return prior ?? new();
        if (tools.ValueKind != JsonValueKind.Object) return new();
        bool? Read(string name, bool? previous) => tools.Field(name) is { ValueKind: not JsonValueKind.Undefined } item
            ? item.Flag("enabled") : previous;
        return new(Read("awareness", prior?.Awareness), Read("messaging", prior?.Messaging), Read("local", prior?.Local),
            Read("cloud", prior?.Cloud), Read("conductor", prior?.Conductor));
    }

    internal static KiroSessionTools FromCatalog(IReadOnlyList<SessionConfigOption> options) => new(
        Read(options, KiroSessionTool.Awareness), Read(options, KiroSessionTool.Messaging),
        Read(options, KiroSessionTool.Local), Read(options, KiroSessionTool.Cloud), Read(options, KiroSessionTool.Conductor));

    internal static bool? Read(IReadOnlyList<SessionConfigOption> options, KiroSessionTool tool, string? required = null)
    {
        try
        {
            var select = KiroSelectors.Select(options, "sessionTools" + tool);
            if (select == null || select.CurrentValue is not ("on" or "off")) return null;
            var choices = new HashSet<string>(StringComparer.Ordinal);
            foreach (var choice in KiroSelectors.Choices(select))
                if (string.IsNullOrWhiteSpace(choice.Value) || !choices.Add(choice.Value)) return null;
            if (!choices.Contains(select.CurrentValue) || (required != null && !choices.Contains(required))) return null;
            return select.CurrentValue == "on";
        }
        // Bad optional selectors must neither enable a write nor take down the observer.
        catch (Exception error) when (error is InvalidDataException or JsonException) { return null; }
    }
}

public static class KiroSessionToolExtensions
{
    /// <summary>Request only the specified settings. Inspect the returned session's actual selectors separately.</summary>
    public static Task<AcpSession> CreateKiroSessionAsync(this AcpClient client, string workingDirectory,
        KiroSessionTools tools, CancellationToken cancellationToken = default) =>
        client.CreateSessionAsync(new NewSessionRequest
        {
            Cwd = workingDirectory, McpServers = [], Meta = tools.Metadata()
        }, cancellationToken);

    /// <summary>Load with explicit settings. Use ordinary LoadSessionAsync to leave saved settings alone.</summary>
    public static Task<AcpSession> LoadKiroSessionAsync(this AcpClient client, string sessionId, string workingDirectory,
        KiroSessionTools tools, CancellationToken cancellationToken = default, Action<SessionNotification>? onReplay = null) =>
        client.LoadSessionAsync(new LoadSessionRequest
        {
            SessionId = sessionId, Cwd = workingDirectory, McpServers = [], Meta = tools.Metadata()
        }, onReplay, cancellationToken);

    /// <summary>Read the current ACP selectors, not the settings requested during startup.</summary>
    public static KiroSessionTools GetKiroSessionTools(this AcpSession session) => KiroSessionTools.FromCatalog(session.ConfigOptions);

    /// <summary>Change one advertised on/off selector. No implicit prerequisites, prompts, retries or rollback.</summary>
    public static async Task<KiroSessionTools> SetKiroSessionToolAsync(this AcpSession session, KiroSessionTool tool,
        bool enabled, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(tool)) throw new ArgumentOutOfRangeException(nameof(tool));
        var value = enabled ? "on" : "off";
        if (KiroSessionTools.Read(session.ConfigOptions, tool, value) == null)
            throw new NotSupportedException($"Kiro did not offer a valid {tool} selector with '{value}'.");
        var reply = await session.SetConfigOptionAsync("sessionTools" + tool, value, cancellationToken).ConfigureAwait(false);
        var latest = session.GetKiroSessionTools();
        if (KiroSessionTools.Read(reply.ConfigOptions, tool) != enabled || latest[tool] != enabled)
            throw new KiroSelectionException($"Kiro did not confirm {tool} = '{value}'.");
        return latest;
    }
}
