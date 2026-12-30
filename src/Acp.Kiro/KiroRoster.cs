using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

/// <summary>A saved session, not an open handle. Description is model-authored text, not a decision queue.</summary>
public sealed record KiroRosterEntry(string SessionId, string WorkingDirectory, string? Title, string? Description,
    string? Status, KiroSessionRelationships? Relationships, KiroSessionTools ReportedTools, bool? ConductorActivated)
{
    /// <summary>Apply only the fields present in a later upsert for this session.</summary>
    public KiroRosterEntry Apply(KiroSessionPatch patch)
    {
        if (patch.SessionId != SessionId) throw new ArgumentException("The patch belongs to another session.", nameof(patch));
        var row = patch.Fields;
        bool Has(string key) => row.Field(key).ValueKind != JsonValueKind.Undefined;
        return this with
        {
            WorkingDirectory = row.Text("cwd") ?? WorkingDirectory,
            Title = Has("title") ? patch.Title : Title,
            Description = Has("description") ? patch.Description : Description,
            Status = Has("status") ? patch.Status : Status,
            Relationships = Has("sessionRelationships") ? patch.Relationships : Relationships,
            ReportedTools = KiroSessionTools.FromSettings(row.Field("sessionTools"), ReportedTools),
            ConductorActivated = Has("conductorActivated") ? patch.ConductorActivated : ConductorActivated
        };
    }
}

public static class KiroRoster
{
    internal static IEnumerable<string> RemovedIds(JsonElement patch)
    {
        if (patch.Field("deleted") is not { ValueKind: JsonValueKind.Array } deleted) yield break;
        foreach (var entry in deleted.EnumerateArray())
            if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                yield return entry.GetString()!;
    }

    public static KiroRosterEntry GetKiroRosterEntry(this SessionInfo row)
    {
        var kiro = KiroMetadata.From(row);
        return new(row.SessionId, row.Cwd, row.Title, kiro.Text("description"), kiro.Text("status"),
            row.GetKiroRelationships(), KiroSessionTools.FromSettings(kiro.Field("sessionTools")),
            kiro.Flag("conductorActivated"));
    }

    /// <summary>Read all list pages without loading or waking sessions. Pages are not an atomic snapshot.</summary>
    public static async Task<IReadOnlyDictionary<string, KiroRosterEntry>> GetKiroRosterAsync(this AcpClient client,
        string? workingDirectory = null, CancellationToken cancellationToken = default)
    {
        var rows = new Dictionary<string, KiroRosterEntry>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await client.ListSessionsAsync(workingDirectory, cursor, cancellationToken).ConfigureAwait(false);
            foreach (var row in page.Sessions)
                if (row == null || string.IsNullOrWhiteSpace(row.SessionId) || !rows.TryAdd(row.SessionId, row.GetKiroRosterEntry()))
                    throw new InvalidDataException("Kiro returned an empty or duplicate roster identity.");
            cursor = page.NextCursor;
            if (cursor != null && !seen.Add(cursor)) throw new InvalidDataException("Kiro repeated a session list cursor.");
        } while (cursor != null);
        return rows.AsReadOnly();
    }
}
