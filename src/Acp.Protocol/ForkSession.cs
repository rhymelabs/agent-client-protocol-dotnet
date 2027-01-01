using System.Text.Json;
using System.Text.Json.Serialization;

namespace Acp.Protocol;

// Handwritten, unstable ACP v1 subset. Not part of the pinned stable schema.
public sealed record ForkSessionRequest : AcpObject
{
    [JsonPropertyName("sessionId")] public required string SessionId { get; init; }
    [JsonPropertyName("cwd")] public required string Cwd { get; init; }
}

/// <summary>A new session ID, not an open handle or a replay of the source.</summary>
public sealed record ForkSessionResponse : AcpObject
{
    [JsonPropertyName("sessionId")] public required string SessionId { get; init; }
    [JsonPropertyName("modes")] public JsonElement? Modes { get; init; }
    [JsonPropertyName("configOptions")] public SessionConfigOption[]? ConfigOptions { get; init; }
}

[JsonSerializable(typeof(ForkSessionRequest))]
[JsonSerializable(typeof(ForkSessionResponse))]
public sealed partial class AcpJson;
