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

    public static void ClearedWithoutInjection(string source, string message, object[] events)
    {
        int queue = Array.FindIndex(events, e => e is KiroSteeringQueued q && q.SessionId == source && q.MessageId == message);
        int clear = Array.FindIndex(events, e => e is KiroSteeringCleared c && c.SessionId == source &&
            c.MatchedQueuedMessageIds.Contains(message));
        Require(queue >= 0 && clear > queue, "missing ordered queue and clear evidence");
        Require(!events.OfType<KiroSteeringInjected>().Any(i => i.SessionId == source && i.MessageId == message),
            "observed steering injection");
    }

    public sealed record TargetRefusal(string Session, string Tool, string Recipient);

    public static void TargetDenied(KiroPeerRequest send, object[] events, int hostDeclines)
    {
        Require(hostDeclines == 0, "unexpected host permission request");
        SingleTurn(events, send.SenderSessionId, UpdateScope.DuringPrompt);
        Require(events.OfType<KiroPeerSend>().ToArray() is [{ Phase: KiroPeerSendPhase.Attempted } start,
            { Phase: KiroPeerSendPhase.ToolFailed } failure] && start.SessionId == send.SenderSessionId &&
            start.RecipientSessionId == send.RecipientSessionId && start.Message == send.Message &&
            failure.SessionId == start.SessionId && failure.ToolCallId == start.ToolCallId &&
            failure.RecipientSessionId == send.RecipientSessionId && failure.Message == send.Message &&
            events.OfType<TargetRefusal>().ToArray() is [var denial] &&
            denial == new TargetRefusal(start.SessionId, start.ToolCallId, send.RecipientSessionId), "missing explicit target denial");
        Require(!events.OfType<KiroPeerMessage>().Any() && !events.OfType<KiroTurn>().Any(t => t.SessionId == send.RecipientSessionId),
            "unexpected recipient activity");
    }

    public static bool Ended(object[] events, string session) =>
        events.OfType<KiroTurn>().Any(t => t.SessionId == session && t.Phase == KiroTurnPhase.Ended);

    // Readiness is not a verdict: CheckHop still validates exact identities, counts and outcomes.
    public static bool HopFinished(Hop hop, object[] events, bool busy = false)
    {
        var send = hop.Send;
        if (!Ended(events, send.SenderSessionId) || !events.OfType<KiroPeerSend>().Any(s =>
            s.SessionId == send.SenderSessionId && s.RecipientSessionId == send.RecipientSessionId &&
            s.Message == send.Message && s.Phase is KiroPeerSendPhase.ToolCompleted or KiroPeerSendPhase.ToolFailed))
            return false;
        if (hop.Deny) return true;
        return Ended(events, send.RecipientSessionId) && events.OfType<KiroPeerMessage>().Any(m =>
            m.SessionId == send.RecipientSessionId && m.CallerSessionId == send.SenderSessionId && m.Message == send.Message &&
            (!busy || events.OfType<KiroSteeringInjected>().Any(i => i.SessionId == m.SessionId &&
                i.CallerSessionId == m.CallerSessionId && i.NotifyId == m.NotifyId)));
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
