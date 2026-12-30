using System.Collections.Concurrent;
using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

/// <summary>Three independent reports, not a progression. Null means no reliable observation.</summary>
public sealed record KiroConductorState(string SessionId, bool? Enabled = null, bool? Offered = null, bool? Activated = null);

// Writes occur on the connection reader. Consumers can also read the latest immutable snapshot.
internal sealed class KiroConductor(Action<KiroActivity> emit)
{
    readonly ConcurrentDictionary<string, KiroConductorState> states = new(StringComparer.Ordinal);

    public KiroConductorState Get(string id) => states.GetValueOrDefault(id) ?? new(id);
    public void Forget(string id) => states.TryRemove(id, out _);
    public void Clear() => states.Clear();

    public void Catalog(string id, IReadOnlyList<SessionConfigOption> options)
    {
        var enabled = KiroSessionTools.Read(options, KiroSessionTool.Conductor);
        Publish(Get(id) with { Enabled = enabled });
    }

    public void Activation(string id, JsonElement fields)
    {
        // Load replies often omit this field after the roster has already reported activation.
        if (fields.Field("conductorActivated").ValueKind != JsonValueKind.Undefined)
            Publish(Get(id) with { Activated = fields.Flag("conductorActivated") });
    }

    public void Resources(string id, JsonElement data)
    {
        var items = data.Field("items");
        bool? offered = null;
        if (data.Text("status") == "success" && items.ValueKind == JsonValueKind.Array)
        {
            offered = false;
            foreach (var item in items.EnumerateArray())
            {
                var type = item.Text("type");
                var uri = item.Text("uri");
                if (type == "skill" && uri == "bundled://conductor")
                {
                    offered = true;
                    break;
                }
                // Only a complete catalog can establish absence.
                if (type == null || (type == "skill" && uri == null)) offered = null;
            }
        }
        Publish(Get(id) with { Offered = offered });
    }

    void Publish(KiroConductorState next)
    {
        if (Get(next.SessionId) == next) return;
        states[next.SessionId] = next;
        emit(next);
    }
}
