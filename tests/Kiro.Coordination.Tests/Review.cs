using System.Text.Json;
using Acp;
using Acp.Kiro;

namespace Coordination;

// Each expected question has one slot. Seeing a question is not evidence of delivery.
internal sealed class Hop(KiroPeerRequest send, bool unsolicited = false, bool deny = false)
{
    public KiroPeerRequest Send => send;
    public bool Unsolicited => unsolicited;
    public bool Deny => deny;
    public TaskCompletionSource<(string ToolId, AgentTurnIdentity? Turn)> Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? Hold { get; init; }
}

internal sealed class Review(string workspace)
{
    public volatile Hop[] Hops = [];
    public string? SkillSession;
    public int Declined;
    public AcpClientOptions Options => new()
    {
        RequestPermissionAsync = (context, ct) => Decide(context, null, ct),
        AgentTurnPermissions = new KiroPeerPermissions(async (a, ct) => await Decide(a.Context, a.Turn, ct) != null)
    };

    async ValueTask<string?> Decide(PermissionContext context, AgentTurnIdentity? turn, CancellationToken ct)
    {
        var request = context.Request;
        if (!ct.IsCancellationRequested && context.Invocation is { Status: "pending" or "in_progress" } call &&
            call.ToolCallId == request.ToolCall.ToolCallId && !string.IsNullOrWhiteSpace(call.ToolCallId) &&
            request.GetKiroPermission() is { Consent: { AskType: "implicit" } consent } permission &&
            consent.WorkspaceRoot == workspace && permission.RequesterSessionId == request.SessionId &&
            request.Meta is { } meta && meta.TryGetProperty("kiro", out var kiro) &&
            kiro.TryGetProperty("askKind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.ValueEquals("tool_call_approval") &&
            (!kiro.TryGetProperty("replay", out var replay) || replay.ValueKind == JsonValueKind.False) &&
            request.Options.Where(o => o.Kind == "allow_once").ToArray() is [{ OptionId: var once }] &&
            !string.IsNullOrWhiteSpace(once))
        {
            foreach (var hop in Hops)
            {
                if (hop.Unsolicited != (turn != null) || !hop.Send.Matches(context) ||
                    !hop.Asked.TrySetResult((call.ToolCallId, turn))) continue;
                if (hop.Hold != null) await hop.Hold.Task.WaitAsync(ct);
                return hop.Deny ? null : once;
            }
            if (turn == null && permission.ToolId == "disclose_context" &&
                consent is { Capability: "skill", Resource: "conductor" } && call.Name is null or "disclose_context" &&
                request.ToolCall.Name is null or "disclose_context" && IsConductor(call.RawInput) &&
                (request.ToolCall.RawInput == null || IsConductor(request.ToolCall.RawInput)) &&
                SkillSession is { } expected && expected == request.SessionId &&
                Interlocked.CompareExchange(ref SkillSession, null, expected) == expected) return once;
        }
        Interlocked.Increment(ref Declined);
        return null;
    }

    static bool IsConductor(JsonElement? input) => input is { ValueKind: JsonValueKind.Object } item &&
        item.EnumerateObject().ToArray() is [{ Name: "id", Value.ValueKind: JsonValueKind.String } id] &&
        id.Value.ValueEquals("skill::conductor");
}
