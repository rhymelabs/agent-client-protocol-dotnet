using System.Text.Json;
using Acp.Protocol;
using static Acp.Kiro.KiroSelectors;

namespace Acp.Kiro;

public sealed record KiroModel(string Id, string Name, IReadOnlyList<string> EffortLevels, string? DefaultEffort);

/// <summary>One session snapshot. A model's default effort is not its current effort.</summary>
public sealed record KiroModelCatalog(string CurrentModelId, string? CurrentEffort,
    IReadOnlyList<KiroModel> Models, IReadOnlyList<string> EffortOptions)
{
    internal KiroModel RequireOffered(string modelId) => Models.SingleOrDefault(m => m.Id == modelId)
        ?? throw new KiroSelectionException($"Kiro does not offer model '{modelId}'.");

    internal void RequireModel(string modelId, string? desiredEffort)
    {
        if (CurrentModelId != modelId)
            throw new KiroSelectionException($"Kiro reported model '{CurrentModelId}', expected '{modelId}'.");
        var model = RequireOffered(modelId);
        if (desiredEffort != null && (!model.EffortLevels.Contains(desiredEffort) || !EffortOptions.Contains(desiredEffort)))
            throw new KiroSelectionException($"Kiro does not offer effort '{desiredEffort}' on '{modelId}'.");
    }

    internal void RequireCurrent(string modelId, string? effort)
    {
        RequireModel(modelId, effort);
        if (effort != null && CurrentEffort != effort)
            throw new KiroSelectionException($"Kiro did not confirm effort '{effort}' on '{modelId}'.");
    }

    internal static bool IsReady(IReadOnlyList<SessionConfigOption> options, bool restored)
    {
        var model = Select(options, "model");
        if (model == null) return false;
        // A cold session/load can give us just the saved pair before Kiro has fetched
        // the picker. One model with actual Kiro metadata is a valid catalog, though.
        bool savedPair = restored && model.Options is [var row] && row.Text("value") == model.CurrentValue &&
            row.Field("_meta").Field("kiro").ValueKind == JsonValueKind.Undefined &&
            Select(options, "effortLevel") is { Options: [var level] } effort && level.Text("value") == effort.CurrentValue;
        return !savedPair;
    }

    internal static KiroModelCatalog Parse(IReadOnlyList<SessionConfigOption> options)
    {
        var model = Select(options, "model") ?? throw new InvalidDataException("Kiro omitted the model selector.");
        var effort = Select(options, "effortLevel");
        var models = Choices(model).Select(ToModel).ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (models.Any(m => string.IsNullOrWhiteSpace(m.Id) || !ids.Add(m.Id)))
            throw new InvalidDataException("Kiro supplied an empty or duplicate model ID.");
        string[] levels = effort == null ? [] : Choices(effort).Select(option => option.Value).ToArray();
        return new(model.CurrentValue, effort?.CurrentValue, Array.AsReadOnly(models), Array.AsReadOnly(levels));
    }

    static KiroModel ToModel(SessionConfigSelectOption choice)
    {
        var kiro = KiroMetadata.From(choice);
        var values = kiro.Field("effortLevels");
        // Bad optional metadata disables effort for this model, not the whole picker.
        if (values.ValueKind != JsonValueKind.Array || kiro.Field("hasEffort").ValueKind == JsonValueKind.False)
            return new(choice.Value, choice.Name, [], null);
        var levels = new List<string>();
        foreach (var entry in values.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(entry.GetString()))
                return new(choice.Value, choice.Name, [], null);
            levels.Add(entry.GetString()!);
        }
        var fallback = kiro.Text("defaultEffortLevel");
        return new(choice.Value, choice.Name, levels.AsReadOnly(),
            fallback != null && levels.Contains(fallback) ? fallback : null);
    }
}

internal static class KiroMetadata
{
    public static JsonElement From(AcpObject? item) => item?.Meta?.Field("kiro") ?? default;

    internal static JsonElement Field(this JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) ? value : default;

    internal static bool? Flag(this JsonElement json, string name) =>
        json.Field(name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } value ? value.GetBoolean() : null;

    internal static string? Text(this JsonElement json, string name) =>
        json.Field(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
