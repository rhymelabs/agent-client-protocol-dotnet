using System.Text.Json;
using Acp.Protocol;

namespace Acp;

/// <summary>The unmodified request and, if observed, the matching live tool call before this request.</summary>
public sealed record PermissionContext(RequestPermissionRequest Request, ToolInvocation? Invocation);

/// <summary>Agent-reported context for display, not authorization. RawInput can contain sensitive data.</summary>
public sealed record ToolInvocation(string ToolCallId, string Title, string? Name, string? Kind, string? Status,
    JsonElement? RawInput);

// The reader owns this turn's ledger. A host decision receives a snapshot, not the ledger.
internal sealed class PendingTools
{
    readonly Dictionary<string, ToolInvocation> active = new(StringComparer.Ordinal);

    public PermissionContext Describe(RequestPermissionRequest request) =>
        new(request, active.GetValueOrDefault(request.ToolCall.ToolCallId));

    // Even an update with no prior invocation can invalidate an outstanding permission stub.
    public string? Observe(SessionUpdate update, JsonElement wire)
    {
        switch (update)
        {
            case ToolCall call:
                Store(new(call.ToolCallId, call.Title, call.Name, call.Kind, call.Status, call.RawInput));
                return call.ToolCallId;
            case ToolCallUpdateNotification change:
                if (!active.TryGetValue(change.ToolCallId, out var prior)) return change.ToolCallId;
                Store(prior with
                {
                    Title = change.Title ?? prior.Title,
                    Name = change.Name ?? prior.Name,
                    Kind = change.Kind ?? prior.Kind,
                    Status = change.Status ?? prior.Status,
                    // Explicit null clears the input. An omitted field leaves the previous value intact.
                    RawInput = wire.TryGetProperty("rawInput", out _) ? change.RawInput : prior.RawInput
                });
                return change.ToolCallId;
            default: return null;
        }
    }

    void Store(ToolInvocation call)
    {
        if (call.Status is "completed" or "failed" or "cancelled") active.Remove(call.ToolCallId);
        else active[call.ToolCallId] = call;
    }
}
