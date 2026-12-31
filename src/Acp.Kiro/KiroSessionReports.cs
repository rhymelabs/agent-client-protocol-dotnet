using System.Text.Json;
using static Acp.Kiro.KiroInteractionFields;

namespace Acp.Kiro;

/// <summary>Remote configuration telemetry, not permission or evidence of effective network isolation.</summary>
public sealed record KiroNetworkConfiguration(string SessionId, JsonElement Fields)
{
    public string? NetworkAccess => Fields.Text("networkAccess");
    public IReadOnlyList<string>? CustomDomains => Identifiers(Fields.Field("customDomains"));
    public JsonElement VpcConnection => Fields.Field("vpcConnection");
}

public sealed record KiroRepository(string ProviderType, string Name, JsonElement Fields);

/// <summary>Reported bindings, not proof of a clone or a reason to access a repository.</summary>
public sealed record KiroRepositoriesUpdate(string SessionId, IReadOnlyList<KiroRepository> Repositories)
{
    internal static KiroRepositoriesUpdate? Parse(string sessionId, JsonElement rows)
    {
        if (rows.ValueKind != JsonValueKind.Array) return null;
        var repositories = new List<KiroRepository>();
        foreach (var row in rows.EnumerateArray())
        {
            if (Identifier(row, "providerType") is not string provider || Identifier(row, "name") is not string name)
                return null;
            repositories.Add(new(provider, name, row));
        }
        return new(sessionId, repositories.AsReadOnly());
    }
}

/// <summary>Display suggestions only. Never submitted automatically.</summary>
public sealed record KiroSuggestedPrompts(string SessionId, IReadOnlyList<string> Prompts);

/// <summary>Reported first-token timing, possibly a later correction. Not a turn start or completion.</summary>
public sealed record KiroTurnTiming(string SessionId, string? ExecutionId, string? TurnId,
    double PromptReceivedAt, double? ModelRequestSentAt, double? FirstTokenReceivedAt, double FirstChunkEmittedAt,
    JsonElement Ttft)
{
    internal static KiroTurnTiming? Parse(string sessionId, JsonElement info)
    {
        var ttft = info.Field("ttft");
        if (!Identity("executionId", out var execution) || !Identity("turnId", out var turn) ||
            Number("promptReceivedAt") is not double start || Number("firstChunkEmittedAt") is not double end ||
            end < start) return null;
        var request = Number("modelRequestSentAt");
        var token = Number("firstTokenReceivedAt");
        if (request < start || request > end || token < (request ?? start) || token > end) return null;
        return new(sessionId, execution, turn, start, request, token, end, ttft);

        bool Identity(string key, out string? value)
        {
            var outer = Identifier(info, key);
            var inner = Identifier(ttft, key);
            value = outer ?? inner;
            return (outer != null || info.Field(key).ValueKind == JsonValueKind.Undefined) &&
                (inner != null || ttft.Field(key).ValueKind == JsonValueKind.Undefined) &&
                (outer == null || inner == null || outer == inner);
        }

        double? Number(string key) => ttft.Field(key) is { ValueKind: JsonValueKind.Number } field &&
            field.TryGetDouble(out var n) && double.IsFinite(n) && n >= 0 ? n : null;
    }
}
