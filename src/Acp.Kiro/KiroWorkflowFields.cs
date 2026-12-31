using System.Text.Json;

namespace Acp.Kiro;

/// <summary>A catalog entry, not an approval to execute. Invalid recipes may still be listed.</summary>
public sealed record KiroWorkflowRecipe(string Name, string Source, bool BuiltIn, JsonElement Fields)
{
    public string? Description => Fields.Text("description");
    public string? ValidationError => Fields.Text("validationError");

    internal static KiroWorkflowRecipe? Parse(JsonElement row) =>
        KiroWorkflowFields.NonBlank(row, "name") is string name && KiroWorkflowFields.NonBlank(row, "source") is string source &&
        row.Flag("builtIn") is bool builtIn ? new(name, source, builtIn, row) : null;
}

internal static class KiroWorkflowFields
{
    internal static string? NonBlank(JsonElement fields, string name) =>
        fields.Text(name) is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

    internal static int? Count(JsonElement fields, string name) =>
        fields.Field(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) && n >= 0 ? n : null;

    // Don't turn malformed catalogs or paths into empty or partial ones.
    internal static IReadOnlyList<T>? Rows<T>(JsonElement values, Func<JsonElement, T?> parse) where T : class
    {
        if (values.ValueKind != JsonValueKind.Array) return null;
        var rows = new List<T>();
        foreach (var value in values.EnumerateArray())
        {
            if (parse(value) is not { } row) return null;
            rows.Add(row);
        }
        return rows.AsReadOnly();
    }

    internal static IReadOnlyList<string>? Strings(JsonElement values) => Rows(values, value =>
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null);
}
