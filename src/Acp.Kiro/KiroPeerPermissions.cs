using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

/// <summary>A reported send in a turn started outside a client prompt. Message text is untrusted.</summary>
public sealed record KiroPeerApproval(AgentTurnIdentity Turn, KiroPeerRequest Send, PermissionContext Context);

/// <summary>Opt in to reviewing single local peer sends during unsolicited Kiro turns. No other tool is eligible.</summary>
/// <remarks>Install on AcpClientOptions.AgentTurnPermissions. The host still checks the workspace,
/// authorized route, message, budget and current assignment. True selects allow_once for this question only.</remarks>
public sealed class KiroPeerPermissions(Func<KiroPeerApproval, CancellationToken, ValueTask<bool>> review)
    : IAgentTurnPermissions
{
    readonly Func<KiroPeerApproval, CancellationToken, ValueTask<bool>> decide = review ?? throw new ArgumentNullException(nameof(review));

    static bool MatchesTurn(JsonElement meta, AgentTurnIdentity turn) =>
        (meta.Field("turnId").ValueKind == JsonValueKind.Undefined || meta.Text("turnId") == turn.TurnId) &&
        (meta.Field("executionId").ValueKind == JsonValueKind.Undefined ||
            (turn.ExecutionId != null && meta.Text("executionId") == turn.ExecutionId));

    AgentTurnIdentity? IAgentTurnPermissions.TrackTurn(AgentTurnIdentity? current, SessionNotification update)
    {
        var meta = KiroMetadata.From(update.Update.Value as AcpObject);
        if (meta.Field("replay").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False)) return null;
        // A wake reason may arrive only after a tool ask. Require an actual live start, not a
        // notification, a title or an isolated chunk. Ambiguous boundaries revoke the scope.
        if (update.Update is SessionInfoUpdate)
        {
            switch (meta.Text("kind"))
            {
                case "turn_start":
                    if (current != null || meta.Text("turnId") is not { } id) return null;
                    var execution = meta.Text("executionId");
                    if (meta.Field("executionId").ValueKind != JsonValueKind.Undefined && string.IsNullOrWhiteSpace(execution)) return null;
                    return new(id, execution);
                case "turn_completion" or "turn_end": return null;
            }
        }
        return current != null && MatchesTurn(meta, current) ? current : null;
    }

    IEnumerable<string> IAgentTurnPermissions.RevokedSessions(ExtensionNotification notification) =>
        notification.Method == "_kiro/sessions/changed" ? KiroRoster.RemovedIds(notification.Params) : [];

    ValueTask<bool> IAgentTurnPermissions.AllowOnceAsync(AgentTurnIdentity turn, PermissionContext context, CancellationToken ct)
    {
        var request = context.Request;
        var meta = KiroMetadata.From(request);
        if (!ct.IsCancellationRequested && meta.Text("askKind") == "tool_call_approval" && MatchesTurn(meta, turn) &&
            context.Invocation is { Status: "pending" or "in_progress", RawInput: { } input } &&
            request.GetKiroPermission()?.SendMessage is { } send)
        {
            var severity = input.Text("severity") == "warning" ? KiroMessageSeverity.Warning : KiroMessageSeverity.Info;
            var proposal = new KiroPeerRequest(request.SessionId, send.RecipientSessionId, send.Message, severity);
            if (proposal.Matches(context)) return decide(new(turn, proposal, context), ct);
        }
        return ValueTask.FromResult(false);
    }
}
