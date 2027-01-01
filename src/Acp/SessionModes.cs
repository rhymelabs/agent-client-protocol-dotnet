using System.Text.Json;
using Acp.Protocol;

namespace Acp;

/// <summary>Last reported standard mode and the choices advertised at setup. An update alone offers no choices.</summary>
public sealed record SessionModes(string? CurrentModeId, IReadOnlyList<SessionMode> AvailableModes)
{
    internal static SessionModes FromSetup(JsonElement? raw, string? early)
    {
        if (raw is not { ValueKind: JsonValueKind.Object } json) return new(early, []);
        SessionModeState state;
        try { state = json.Deserialize(AcpJson.Default.SessionModeState)!; }
        catch (JsonException) { return new(early, []); } // Optional; the original stays on Initial.

        if (string.IsNullOrWhiteSpace(state.CurrentModeId)) return new(early, []);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mode in state.AvailableModes)
            if (mode == null || string.IsNullOrWhiteSpace(mode.Id) || !ids.Add(mode.Id))
                return new(state.CurrentModeId, []);
        return new(state.CurrentModeId, Array.AsReadOnly(state.AvailableModes));
    }
}
