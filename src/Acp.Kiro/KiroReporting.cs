using System.Collections.Frozen;
using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

public sealed record KiroCapabilities(bool SharedModelPicker, bool ModelFallbackReporting,
    IReadOnlySet<string> ExtensionMethods);

/// <summary>A report from the agent. Neither event changes the configured model.</summary>
public closed record KiroModelEvent(string SessionId);
public sealed record KiroModelRouted(string SessionId, string? Message, string? From, string? To)
    : KiroModelEvent(SessionId);
public sealed record KiroModelFallback(string SessionId, string? From, string? To, string? Trigger,
    string? Reason, string? Scope, string? AgentSubtaskId) : KiroModelEvent(SessionId);

/// <summary>A reported child-side projection. An empty projection has no parent; a missing one is unknown.</summary>
public sealed record KiroSessionRelationships(string? ParentSessionId);

public static class KiroReporting
{
    public static KiroSessionRelationships? GetKiroRelationships(this SessionInfo row) =>
        Relationships(KiroMetadata.From(row));

    public static KiroSessionRelationships? GetKiroRelationships(this SessionStart start) =>
        Relationships(KiroMetadata.From(start.Value as AcpObject));

    internal static KiroSessionRelationships? Relationships(JsonElement fields, string key = "sessionRelationships")
    {
        var links = fields.Field(key);
        if (links.ValueKind != JsonValueKind.Object) return null;
        if (!links.TryGetProperty("parent", out var parent)) return new(null);
        return parent.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(parent.GetString())
            ? new(parent.GetString()) : null;
    }

    public static KiroCapabilities GetKiroCapabilities(this InitializeResponse response)
    {
        var kiro = KiroMetadata.From(response.AgentCapabilities);
        var methods = kiro.Field("extensionMethods");
        var extensions = methods.ValueKind == JsonValueKind.Array
            ? methods.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String)
                .Select(m => m.GetString()!).Where(m => !string.IsNullOrWhiteSpace(m)).ToFrozenSet(StringComparer.Ordinal)
            : FrozenSet<string>.Empty;
        return new(kiro.Field("sharedModelPicker").ValueKind == JsonValueKind.True,
            kiro.Field("modelFallbackReporting").ValueKind == JsonValueKind.True, extensions);
    }

    /// <summary>Interpret only V3 session-info metadata. Unknown kinds remain available on the original update.</summary>
    public static KiroModelEvent? GetKiroModelEvent(this SessionNotification notification)
    {
        if (notification.Update is not SessionInfoUpdate info) return null;
        var kiro = KiroMetadata.From(info);
        return kiro.Text("kind") switch
        {
            "model_routed" => new KiroModelRouted(notification.SessionId, kiro.Text("message"),
                kiro.Text("from"), kiro.Text("to")),
            "model_fallback" => new KiroModelFallback(notification.SessionId, kiro.Text("from"), kiro.Text("to"),
                kiro.Text("trigger"), kiro.Text("reason"), kiro.Text("scope"), kiro.Text("agentSubtaskId")),
            _ => null
        };
    }
}
