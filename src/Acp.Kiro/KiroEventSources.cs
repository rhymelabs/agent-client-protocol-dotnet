using System.Text.Json;
using System.Text.Json.Nodes;

namespace Acp.Kiro;

/// <summary>One session's event inventory. Null subscriptions means unreported, not an empty list.</summary>
public sealed record KiroEventInventory(string SessionId, IReadOnlyList<KiroEventSource> Sources,
    IReadOnlyList<JsonElement>? Subscriptions, JsonElement Fields);

/// <summary>Source is an opaque identifier, not a display label or an MCP server name.</summary>
public sealed record KiroEventSource(string Source, string? Label, IReadOnlyList<KiroEventType> Types, JsonElement Fields);
public sealed record KiroEventType(string Name, string? Description, JsonElement Fields);

public static class KiroEventSources
{
    const string ListMethod = "_kiro/events/list";

    /// <summary>Inspect a status push independently of support for the list method.</summary>
    public static KiroEventInventory? GetKiroEventStatus(this ExtensionNotification notification)
    {
        var sessionId = notification.Params.Text("sessionId");
        return notification.Method == "_kiro/events/status" && !string.IsNullOrWhiteSpace(sessionId)
            ? Read(sessionId, notification.Params) : null;
    }

    /// <summary>Read event sources for a resident session. Does not load, subscribe or retry.</summary>
    public static async Task<KiroEventInventory> ListKiroEventSourcesAsync(this AcpClient client, string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!client.Agent.GetKiroCapabilities().ExtensionMethods.Contains(ListMethod))
            throw new NotSupportedException($"Kiro did not advertise {ListMethod}.");

        var request = new JsonObject { ["sessionId"] = sessionId };
        var reply = await client.CallExtensionAsync(ListMethod, JsonElement.Parse(request.ToJsonString()), cancellationToken)
            .ConfigureAwait(false);
        // List results normally omit the session ID. Never relabel a conflicting echo.
        if (reply.Field("sessionId").ValueKind != JsonValueKind.Undefined && reply.Text("sessionId") != sessionId)
            throw new InvalidDataException("Kiro returned a mismatched event inventory session ID.");
        return Read(sessionId, reply) ?? throw new InvalidDataException("Kiro returned a malformed event inventory.");
    }

    static KiroEventInventory? Read(string sessionId, JsonElement data)
    {
        if (data.Field("sources") is not { ValueKind: JsonValueKind.Array } sources) return null;
        var subscriptions = data.Field("subscriptions");
        if (subscriptions.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array)) return null;

        var rows = new List<KiroEventSource>();
        foreach (var row in sources.EnumerateArray())
        {
            var source = row.Text("source");
            if (string.IsNullOrWhiteSpace(source) || row.Field("types") is not { ValueKind: JsonValueKind.Array } types)
                return null;
            var entries = new List<KiroEventType>();
            foreach (var type in types.EnumerateArray())
            {
                var name = type.Text("name");
                if (string.IsNullOrWhiteSpace(name)) return null;
                entries.Add(new(name, type.Text("description"), type));
            }
            rows.Add(new(source, row.Text("label"), entries.AsReadOnly(), row));
        }
        return new(sessionId, rows.AsReadOnly(), subscriptions.ValueKind == JsonValueKind.Array
            ? Array.AsReadOnly(subscriptions.EnumerateArray().ToArray()) : null, data);
    }
}
