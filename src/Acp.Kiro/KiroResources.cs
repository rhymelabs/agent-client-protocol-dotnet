using System.Text.Json;

namespace Acp.Kiro;

public enum KiroResourceCatalog { ProgressiveContext, Powers, Steering }

/// <summary>One pushed catalog. Items is null unless a successful report included an array of objects.</summary>
public sealed record KiroResourceInventory(string SessionId, KiroResourceCatalog Catalog, string? Status,
    IReadOnlyList<KiroResource>? Items, JsonElement Fields);

/// <summary>Resource metadata only. The URI is opaque and is never dereferenced.</summary>
public sealed record KiroResource(JsonElement Fields)
{
    public string? Type => Fields.Text("type");
    public string? Name => Fields.Text("name");
    public string? Uri => Fields.Text("uri");
    public string? Scope => Fields.Text("scope");
    public string? Description => Fields.Text("description");
    public string? Inclusion => Fields.Text("inclusion");
}

public static class KiroResources
{
    /// <summary>Inspect a resource notification without merging catalogs, sessions or successive reports.</summary>
    public static KiroResourceInventory? GetKiroResources(this ExtensionNotification notification)
    {
        var data = notification.Params;
        var sessionId = data.Text("sessionId");
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var status = data.Text("status");
        return notification.Method switch
        {
            "_kiro/progressive_context/items_changed" => new(sessionId, KiroResourceCatalog.ProgressiveContext,
                status, Items("items"), data),
            "_kiro/powers/items_changed" => new(sessionId, KiroResourceCatalog.Powers, status, Items("powers"), data),
            "_kiro/steering/documents_changed" => new(sessionId, KiroResourceCatalog.Steering, status, Items("documents"), data),
            _ => null
        };

        IReadOnlyList<KiroResource>? Items(string key)
        {
            if (status != "success" || data.Field(key) is not { ValueKind: JsonValueKind.Array } items) return null;
            var rows = new List<KiroResource>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return null;
                rows.Add(new(item));
            }
            return rows.AsReadOnly();
        }
    }
}
