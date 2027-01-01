using Acp;
using Acp.Kiro;
using static Coordination.Evidence;

namespace Coordination;

internal sealed record Participant(AcpSession Session, KiroSelection Selection)
{
    public string Id => Session.Id;
}

internal sealed class Messaging(Trial run, Participant a, Participant b, Participant c)
{
    // Fixed protocol, unpredictable payloads. Neither marker is supplied in the relay setup or leaf check.
    readonly string accepted = $"ORBIT {Guid.NewGuid():N}";
    readonly string rejected = $"ORBIT {Guid.NewGuid():N}";
    readonly List<KiroPeerMessage> receipts = [];
    CancellationToken Ct => run.Token;

    Task Send(Participant sender, Hop hop) => run.Prompt(sender.Selection.PromptPeerMessageAsync(hop.Send, Ct));

    void Delivered(Hop hop, object[] sample, bool busy = false)
    {
        var note = CheckHop(hop, sample)!;
        receipts.Add(note);
        var end = SingleTurn(sample, note.SessionId, busy ? UpdateScope.DuringPrompt : UpdateScope.OutsidePrompt);
        if (busy)
        {
            int steering = Array.FindIndex(sample, e => e is KiroSteeringInjected s && s.SessionId == note.SessionId &&
                s.CallerSessionId == note.CallerSessionId && s.NotifyId == note.NotifyId);
            int start = Array.FindIndex(sample, e => e is KiroTurn t && t.SessionId == note.SessionId && t.Phase == KiroTurnPhase.Started);
            Require(start < Array.IndexOf(sample, note) && Array.IndexOf(sample, note) < steering && steering < Array.IndexOf(sample, end),
                "notice not injected into the original busy turn");
        }
        else Require(end is { AgentInitiated: true, AgentInitiatedReason: "send-message-wake" }, "missing peer wake attribution");
    }

    public async Task Idle()
    {
        run.Begin("idle delivery");
        var mark = run.Mark;
        var hop = new Hop(new(a.Id, b.Id, $"IDLE {Guid.NewGuid():N}. No reply needed."));
        run.Review.Hops = [hop];
        await Send(a, hop);
        var sample = await run.Settle(mark, events => HopFinished(hop, events));
        run.Check("idle delivery and wake", () => Delivered(hop, sample));
    }

    public async Task Busy()
    {
        run.Begin("busy steering");
        var mark = run.Mark;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = new Hop(new(b.Id, c.Id, $"BARRIER {Guid.NewGuid():N}. No reply needed."), deny: true) { Hold = hold };
        var incoming = new Hop(new(a.Id, b.Id, $"BUSY {Guid.NewGuid():N}. No reply needed."));
        run.Review.Hops = [barrier, incoming];
        var occupied = Send(b, barrier);
        try
        {
            // Do not guess at latency. B is inside a real permission callback until A has sent.
            if (await Task.WhenAny(barrier.Asked.Task, occupied) == barrier.Asked.Task) await Send(a, incoming);
        }
        finally
        {
            hold.TrySetResult();
            await occupied;
        }
        var sample = await run.Settle(mark, events => HopFinished(barrier, events) && HopFinished(incoming, events, busy: true));
        run.Check("busy steering without a second turn", () =>
        {
            CheckHop(barrier, sample);
            Delivered(incoming, sample, busy: true);
        });
    }

    public async Task Relays()
    {
        run.Begin("relay briefing");
        int mark = run.Mark;
        var briefing = $"""
            Disposable local test. You are the relay between parent {a.Id} and child {c.Id}.
            For each of the next two peer notifications from {a.Id} whose message is ORBIT followed by a single hex code,
            use send_message exactly once to sessionId {c.Id}, severity info. The message must be the original
            ORBIT, one space, and the original code. Do not copy notification wrappers or add any words.
            If refused, stop. Do not retry, send anything else, or use other tools. For now just reply READY.
            """;
        var result = await run.Prompt(b.Selection.PromptAsync(briefing, Ct));
        var setup = await run.Settle(mark, events => Ended(events, b.Id));
        Require(!setup.OfType<KiroPeerSend>().Any(), "unrequested briefing send");
        run.Check("relay briefing", () => Require(result == "READY", "missing acknowledgement"));
        await Relay(accepted, deny: false);
        await Relay(rejected, deny: true);
        run.Begin("blind leaf check");
        mark = run.Mark;
        var answer = await run.Prompt(c.Selection.PromptAsync(
            "List the complete ORBIT messages you received from peers, one per line, unchanged, most recent last. " +
            "Reply with just the lines, no wrappers or formatting. If none, reply NONE. No tools or sends.", Ct));
        await run.Settle(mark, events => Ended(events, c.Id));
        run.Check("leaf knows only the delivered marker", () => Require(answer == accepted, "incorrect leaf result"));
    }

    async Task Relay(string marker, bool deny)
    {
        run.Begin(deny ? "deny last hop" : "allow last hop");
        var mark = run.Mark;
        var first = new Hop(new(a.Id, b.Id, marker));
        var last = new Hop(new(b.Id, c.Id, marker), unsolicited: true, deny: deny);
        run.Review.Hops = [first, last];
        await Send(a, first);
        var sample = await run.Settle(mark, events => HopFinished(first, events) && HopFinished(last, events));
        run.Check("first hop and relay wake", () => Delivered(first, sample));
        if (deny)
            run.Check("explicit rejection without leaf delivery", () =>
            {
                CheckHop(last, sample);
                Require(!sample.OfType<KiroTurn>().Any(t => t.SessionId == c.Id), "unexpected leaf turn");
            });
        else run.Check("unsolicited forward and leaf wake", () => Delivered(last, sample));
    }

    public void CheckReplay(List<KiroPeerMessage> replay, object[] sample)
    {
        run.Report($"  matched live receipts={receipts.Count} replay matches={receipts.Count(note => replay.Any(r =>
            r.SessionId == note.SessionId && r.NotifyId == note.NotifyId && r.CallerSessionId == note.CallerSessionId && r.Message == note.Message))}");
        run.Check("receipt identities after restart", () =>
        {
            Require(receipts.Count == 5 && receipts.Select(m => (m.SessionId, m.NotifyId)).Distinct().Count() == 5,
                "incomplete live evidence");
            Require(replay.Count == receipts.Count && receipts.All(note => replay.Count(r => r.SessionId == note.SessionId &&
                r.CallerSessionId == note.CallerSessionId && r.NotifyId == note.NotifyId && r.Message == note.Message) == 1),
                "missing, unexpected or changed replay");
        });
        run.Check("history is not live traffic", () => Require(!sample.Any(e => e is KiroTurn or KiroPeerMessage or KiroPeerSend),
            "live activity during restore"));
    }
}
