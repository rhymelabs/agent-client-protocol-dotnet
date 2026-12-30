using Acp;
using Acp.Kiro;

namespace Coordination;

// Only fixed diagnostic labels may leave the test, never wire data or agent-generated text.
internal sealed class CheckFailed(string label) : Exception(label);

internal static class Evidence
{
    public static void Require(bool condition, string label)
    {
        if (!condition) throw new CheckFailed(label);
    }

    public sealed record TargetRefusal(string Session, string Tool);

    public static void TargetDenied(KiroPeerRequest send, object[] events)
    {
        SingleTurn(events, send.SenderSessionId, UpdateScope.DuringPrompt);
        Require(events.OfType<KiroPeerSend>().ToArray() is [{ Phase: KiroPeerSendPhase.Attempted } start,
            { Phase: KiroPeerSendPhase.ToolFailed } failure] && start.SessionId == send.SenderSessionId &&
            start.RecipientSessionId == send.RecipientSessionId && start.Message == send.Message &&
            failure.SessionId == start.SessionId && failure.ToolCallId == start.ToolCallId &&
            events.Contains(new TargetRefusal(start.SessionId, start.ToolCallId)), "missing explicit target denial");
        Require(!events.OfType<KiroPeerMessage>().Any() && !events.OfType<KiroTurn>().Any(t => t.SessionId == send.RecipientSessionId),
            "unexpected recipient activity");
    }

    public static KiroPeerMessage? CheckHop(Hop hop, object[] events)
    {
        var send = hop.Send;
        Require(!events.OfType<TargetRefusal>().Any(r => r.Session == send.SenderSessionId), "target not authorized by Kiro");
        Require(hop.Asked.Task.IsCompletedSuccessfully, "missing exact permission request");
        var (tool, turn) = hop.Asked.Task.Result;
        var sends = events.OfType<KiroPeerSend>().Where(e => e.SessionId == send.SenderSessionId).ToArray();
        Require(sends is [{ Phase: KiroPeerSendPhase.Attempted }, _] && sends.All(e =>
            e.ToolCallId == tool && e.RecipientSessionId == send.RecipientSessionId && e.Message == send.Message),
            "missing, repeated or mismatched send");
        var end = SingleTurn(events, send.SenderSessionId, hop.Unsolicited ? UpdateScope.OutsidePrompt : UpdateScope.DuringPrompt);
        Require(!hop.Unsolicited || (turn != null && turn.TurnId == end.TurnId && turn.ExecutionId == end.ExecutionId), "relay approval outside wake");
        var notices = events.OfType<KiroPeerMessage>().Where(m => m.SessionId == send.RecipientSessionId).ToArray();
        if (hop.Deny)
        {
            Require(sends[1] is { Phase: KiroPeerSendPhase.ToolFailed, RecipientOutcome: "user_rejected" }, "missing explicit rejection");
            Require(notices.Length == 0, "recipient notified despite rejection");
            return null;
        }
        Require(sends[1] is { Phase: KiroPeerSendPhase.ToolCompleted } result && result.ResultSessionId == send.RecipientSessionId,
            "missing successful target result");
        Require(notices is [{ Source: KiroPeerMessageSource.Notice } m] && !string.IsNullOrWhiteSpace(m.NotifyId) &&
            m.CallerSessionId == send.SenderSessionId && m.Message == send.Message, "missing or mismatched recipient notice");
        return notices[0];
    }

    public static KiroTurn SingleTurn(object[] events, string session, UpdateScope scope)
    {
        var turns = events.OfType<KiroTurn>().Where(t => t.SessionId == session &&
            t.Phase is KiroTurnPhase.Started or KiroTurnPhase.Ended or KiroTurnPhase.ObservationLost).ToArray();
        Require(turns is [{ Phase: KiroTurnPhase.Started } start, { Phase: KiroTurnPhase.Ended, StopReason: "end_turn" } end]
            && start.TurnId != null && start.TurnId == end.TurnId && start.StartScope == scope && end.StartScope == scope,
            "expected one matched live turn with the correct prompt scope");
        return turns[1];
    }
}
