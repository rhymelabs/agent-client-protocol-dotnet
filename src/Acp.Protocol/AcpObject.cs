using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Acp.Protocol;

public abstract record AcpObject
{
    [JsonPropertyName("_meta")]
    public JsonElement? Meta { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

// Several ACP cases have exactly the same properties. Match on the wire tag,
// not the shape or order of members. A new tag is different from a missing tag.
internal abstract class TaggedConverter<T>(string key) : JsonConverter<T> where T : struct, IUnion
{
    protected abstract T Decode(string tag, JsonElement json);

    public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var json = JsonElement.ParseValue(ref reader);
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(key, out var tag) ||
            tag.ValueKind != JsonValueKind.String || tag.GetString() is not { Length: > 0 } value)
            throw new JsonException($"Expected a nonempty '{key}' discriminator.");
        return Decode(value, json);
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        var payload = value.Value ?? throw new JsonException($"Missing '{key}' case.");
        JsonSerializer.Serialize(writer, payload, AcpJson.Default.GetTypeInfo(payload.GetType())!);
    }
}
