using System.Text.Json;

namespace Acp.Kiro;

/// <summary>One reported amount. Preserve its unit; never combine unlike units or ongoing session totals.</summary>
public sealed record KiroUsageAmount(decimal Usage, string Unit)
{
    public string? UnitPlural { get; init; }
    public IReadOnlyList<string>? UsedTools { get; init; }
}

/// <summary>Cumulative session snapshot, not the charge for this turn. Empty is not a reported zero.</summary>
public sealed record KiroSessionUsage(string SessionId, IReadOnlyList<KiroUsageAmount>? Credits);

/// <summary>Completion metadata, not the turn_end notification or the prompt RPC result.</summary>
public sealed record KiroTurnCompletion(string? Status, long? ElapsedMilliseconds,
    IReadOnlyList<KiroUsageAmount>? PromptTurnSummaries)
{
    public IReadOnlyList<string>? RequestIds { get; init; }
}

public sealed record KiroContextBucket(ulong Tokens, double Percent);

/// <summary>Current context occupancy. BuiltinTools and McpTools are parts of Tools, not additional tokens.</summary>
public sealed record KiroContextBreakdown(KiroContextBucket? ContextFiles, KiroContextBucket? SessionFiles,
    KiroContextBucket? Memory, KiroContextBucket? YourPrompts, KiroContextBucket? KiroResponses,
    KiroContextBucket? Tools, KiroContextBucket? BuiltinTools, KiroContextBucket? McpTools);

public sealed record KiroContextUsage(string SessionId, double? UsagePercentage, double? SummarizationThreshold,
    KiroContextBreakdown? Breakdown);

internal static class KiroUsage
{
    // A partial list could silently understate usage. Keep a missing/malformed list
    // distinct from an explicit [] (seen on aborted turns) and an explicit zero.
    public static IReadOnlyList<KiroUsageAmount>? Amounts(JsonElement rows)
    {
        if (rows.ValueKind != JsonValueKind.Array) return null;
        var result = new List<KiroUsageAmount>();
        foreach (var row in rows.EnumerateArray())
        {
            var value = row.Field("usage");
            var unit = row.Text("unit");
            if (string.IsNullOrWhiteSpace(unit) || value.ValueKind != JsonValueKind.Number ||
                !value.TryGetDecimal(out var amount) || amount < 0) return null;
            result.Add(new(amount, unit)
            {
                UnitPlural = row.Text("unitPlural"),
                UsedTools = Strings(row.Field("usedTools"))
            });
        }
        return result.AsReadOnly();
    }

    public static KiroSessionUsage Session(string sessionId, JsonElement info) =>
        new(sessionId, Amounts(info.Field("credits")));

    public static KiroTurnCompletion Completion(JsonElement info)
    {
        var elapsed = info.Field("elapsedTime");
        return new(info.Text("status"),
            elapsed.ValueKind == JsonValueKind.Number && elapsed.TryGetInt64(out var ms) && ms >= 0 ? ms : null,
            Amounts(info.Field("promptTurnSummaries"))) { RequestIds = Strings(info.Field("requestIds")) };
    }

    static IReadOnlyList<string>? Strings(JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Array) return null;
        var items = new List<string>();
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())) return null;
            items.Add(value.GetString()!);
        }
        return items.AsReadOnly();
    }

    public static KiroContextUsage Context(string sessionId, JsonElement info)
    {
        var details = info.Field("breakdown");
        var tools = details.Field("tools");
        var breakdown = details.ValueKind != JsonValueKind.Object ? null : new KiroContextBreakdown(
            Bucket(details.Field("contextFiles")), Bucket(details.Field("sessionFiles")), Bucket(details.Field("memory")),
            Bucket(details.Field("yourPrompts")), Bucket(details.Field("kiroResponses")), Bucket(tools),
            Bucket(tools.Field("builtin")), Bucket(tools.Field("mcp")));
        return new(sessionId, Percentage(info.Field("usagePercentage")), Percentage(info.Field("summarizationThreshold")), breakdown);
    }

    static KiroContextBucket? Bucket(JsonElement row)
    {
        var count = row.Field("tokens");
        return count.ValueKind == JsonValueKind.Number && count.TryGetUInt64(out var tokens) &&
            Percentage(row.Field("percent")) is double percent ? new(tokens, percent) : null;
    }

    static double? Percentage(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && number is >= 0 and <= 100 ? number : null;
}
