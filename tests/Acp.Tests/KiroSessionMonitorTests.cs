using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class KiroSessionMonitorTests
{
    static Task Info(ScriptedAgent peer, string session, string metadata) => peer.SendAsync(
        """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"SID","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":INFO}}}}"""
            .Replace("SID", session).Replace("INFO", metadata));

    const string Start = """{"kind":"turn_start","turnId":"t","executionId":"e","timestamp":"2026-12-29T10:00:00Z"}""";
    const string End = """{"kind":"turn_end","turnId":"t","executionId":"e","stopReason":"end_turn"}""";
    const string Wake = """
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"B"},"_meta":{"kiro":{"agentInitiated":true,"agentInitiatedReason":"send-message-wake","turnId":"t","executionId":"e","replayId":"r"}}}}}
        """;
    const string Notice = """
        {"jsonrpc":"2.0","method":"_kiro/session/notify","params":{"sessionId":"B","callerSessionId":"A","sender":"peer","notifyId":"n","severity":"info","message":"FYI","deliveryCount":1}}
        """;

    [Test]
    public async Task Workflow_deletion_wake_has_no_prompt_or_approval_and_empty_summaries_are_not_zero_credit()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(events.Add);
        int approvals = 0;
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = monitor.Observe,
            RequestPermissionAsync = (_, _) => { approvals++; return ValueTask.FromResult<string?>("yes"); }
        });
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/workflow/run_complete","params":{"parentSessionId":"B","workflowId":"w","status":"aborted"}}""");
        await Info(peer, "B", """{"kind":"focus_update","status":"in_progress","activity":{"turnActive":true,"runningWorkflows":0}}""");
        await Info(peer, "B", Start);
        await peer.SendAsync(Wake.Replace("send-message-wake", "workflow-complete-wake"));
        await peer.SendAsync("""{"jsonrpc":"2.0","id":"ask","method":"session/request_permission","params":{"sessionId":"B","toolCall":{"toolCallId":"edit"},"options":[{"optionId":"yes","kind":"allow_once","name":"Yes"}]}}""");
        var answer = await peer.ReceiveAsync();
        await Assert.That(answer.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
        await Info(peer, "B", """{"kind":"turn_completion","turnId":"t","status":"aborted","elapsedTime":1039,"promptTurnSummaries":[]}""");
        await Info(peer, "B", """{"kind":"session_usage","credits":[]}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"upserted":[{"sessionId":"B","status":"idle"}],"deleted":[]}}""");
        await Info(peer, "B", """{"kind":"turn_end","turnId":"t","turnEnd":{"stopReason":"cancelled"}}""");
        await peer.OpenAsync(client); // reader fence
        await Assert.That(approvals).IsEqualTo(0);
        await Assert.That(events is [KiroWorkflowEvent { ParentSessionId: "B", Status: "aborted" },
            KiroSessionFocus { TurnActive: true, RunningWorkflows: 0, PausedWorkflows: null },
            KiroTurn { Phase: KiroTurnPhase.Started, StartScope: UpdateScope.OutsidePrompt, AgentInitiated: null },
            KiroTurn { Phase: KiroTurnPhase.AgentInitiationReported, AgentInitiatedReason: "workflow-complete-wake" },
            KiroTurn { Phase: KiroTurnPhase.CompletionReported, Completion: { ElapsedMilliseconds: 1039, PromptTurnSummaries: [] } },
            KiroSessionUsage { Credits: [] }, KiroSessionPatch { Status: "idle" },
            KiroTurn { Phase: KiroTurnPhase.Ended, Completion.Status: "aborted", StopReason: "cancelled", AgentInitiated: true },
            SessionOpened]).IsTrue();
    }

    [Test]
    public async Task A_peers_turn_can_begin_before_the_senders_reply_and_be_attributed_after_it()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        var a = await peer.OpenAsync(client, "A");
        var sending = a.PromptAsync("Test", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Info(peer, "A", Start);
        await peer.SendAsync(Notice);
        // Even the same turn/execution IDs must not join different sessions. B isn't open locally.
        await Info(peer, "B", Start);
        await Info(peer, "A", End);
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await Assert.That(await sending is [SessionNotification { SessionId: "A" },
            SessionNotification { SessionId: "A" }, PromptResponse]).IsTrue();
        await peer.SendAsync(Wake);
        await peer.SendAsync(Wake);
        await Info(peer, "B", End);
        await peer.OpenAsync(client, "next");
        await Assert.That(events is [SessionOpened,
            KiroTurn { SessionId: "A", Phase: KiroTurnPhase.Started, StartScope: UpdateScope.DuringPrompt },
            KiroSessionNotice { SessionId: "B", CallerSessionId: "A", Sender: "peer", DeliveryCount: 1 },
            KiroPeerMessage { SessionId: "B", CallerSessionId: "A", Source: KiroPeerMessageSource.Notice },
            KiroTurn { SessionId: "B", StartScope: UpdateScope.OutsidePrompt, StartedAt: not null },
            KiroTurn { SessionId: "A", Phase: KiroTurnPhase.Ended, AgentInitiated: null }, PromptReplied { SessionId: "A" },
            KiroTurn { Phase: KiroTurnPhase.AgentInitiationReported },
            KiroTurn { SessionId: "B", Phase: KiroTurnPhase.Ended, AgentInitiatedReason: "send-message-wake" },
            SessionOpened]).IsTrue();
    }

    [Test]
    public async Task A_prompt_reply_does_not_end_a_turn_or_override_explicit_attribution()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        var b = await peer.OpenAsync(client, "B");
        var pending = b.PromptAsync("work", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Info(peer, "B", Start);
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await pending;
        await peer.SendAsync(Wake.Replace("agent_message_chunk", "agent_thought_chunk"));
        await Info(peer, "B", End);
        await peer.OpenAsync(client, "next");
        await Assert.That(events is [SessionOpened, KiroTurn { Phase: KiroTurnPhase.Started }, PromptReplied,
            KiroTurn { Phase: KiroTurnPhase.AgentInitiationReported, StartScope: UpdateScope.DuringPrompt },
            KiroTurn { Phase: KiroTurnPhase.Ended, AgentInitiated: true, AgentInitiatedReason: "send-message-wake" },
            SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Busy_recipient_steering_is_not_a_second_notice_turn_or_workflow_step()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        var b = await peer.OpenAsync(client, "B");
        var receiving = b.PromptAsync("busy", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Info(peer, "B", Start);
        await peer.SendAsync(Notice);
        await Info(peer, "B", """{"kind":"steering_injected","messageId":"n","notification":{"notifyId":"n","sender":"peer","callerSessionId":"A"}}""");
        await Info(peer, "B", End);
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await receiving;
        await Assert.That(events is [SessionOpened, KiroTurn { Phase: KiroTurnPhase.Started },
            KiroSessionNotice { NotifyId: "n" }, KiroPeerMessage { NotifyId: "n" },
            KiroSteeringInjected { NotifyId: "n", MessageId: "n", Sender: "peer" },
            KiroTurn { Phase: KiroTurnPhase.Ended, AgentInitiated: null }, PromptReplied]).IsTrue();
    }

    [Test]
    public async Task Load_history_and_explicit_replay_never_become_live_usage_or_wakes_but_another_session_stays_live()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var raw = new List<SessionNotification>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe, OnSessionUpdate = raw.Add }, loadSession: true);
        var loading = client.LoadSessionAsync("B", Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await Info(peer, "B", Start);
        await peer.SendAsync(Wake);
        await Info(peer, "B", """{"kind":"session_usage","credits":[{"unit":"credit","usage":9}]}""");
        await Info(peer, "A", Start);
        await peer.ReplyAsync(load, "{}");
        await loading;
        await Info(peer, "B", """{"kind":"turn_start","turnId":"old","replay":true}""");
        await Info(peer, "A", End);
        await peer.OpenAsync(client, "next");
        await Assert.That(raw.Count).IsEqualTo(6);
        await Assert.That(events is [KiroTurn { SessionId: "A", StartScope: UpdateScope.OutsidePrompt },
            SessionOpened { SessionId: "B" }, KiroTurn { SessionId: "A", Phase: KiroTurnPhase.Ended }, SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Partial_roster_changes_preserve_presence_and_disconnect_does_not_fabricate_a_turn_end()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new KiroSessionMonitor(item => { events.Add(item); if (item is ConnectionEnded) stopped.SetResult(); });
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        await Info(peer, "A", Start);
        await Info(peer, "B", Start);
        await Info(peer, "A", End.Replace("\"e\"", "\"other\""));
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"upserted":[{"sessionId":"B","sessionRelationships":{"parent":"A"}},{"sessionId":"B","status":"idle"},{"sessionId":"B","sessionRelationships":{}}],"deleted":["A"]}}""");
        peer.Disconnect();
        await stopped.Task.WaitAsync(peer.Deadline);
        await Assert.That(events is [KiroTurn, KiroTurn,
            KiroTurn { ExecutionId: "other", StartScope: null },
            KiroSessionPatch { Relationships.ParentSessionId: "A" }, KiroSessionPatch { Relationships: null },
            KiroSessionPatch { Relationships: { ParentSessionId: null } },
            KiroTurn { SessionId: "A", Phase: KiroTurnPhase.ObservationLost }, KiroSessionRemoved { SessionId: "A" },
            KiroTurn { SessionId: "B", Phase: KiroTurnPhase.ObservationLost, StopReason: null },
            ConnectionEnded { Error: EndOfStreamException }]).IsTrue();
    }

    [Test]
    public async Task Context_occupancy_turn_charges_and_session_totals_have_different_meanings()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        await Info(peer, "A", Start);
        await Info(peer, "A", """{"kind":"context_usage","usagePercentage":1.2,"summarizationThreshold":80,"breakdown":{"memory":{"tokens":0,"percent":0},"tools":{"tokens":4960,"percent":0.5,"builtin":{"tokens":4960,"percent":0.5}},"yourPrompts":{"tokens":40,"percent":0.1},"kiroResponses":{"tokens":110,"percent":0.3}}}""");
        await Info(peer, "A", """{"kind":"turn_completion","turnId":"t","status":"success","requestIds":["r1","r2"],"promptTurnSummaries":[{"usage":0.0410876807628524,"unit":"credit","unitPlural":"credits","usedTools":["read"]},{"usage":0,"unit":"future"}]}""");
        await Info(peer, "A", """{"kind":"session_usage","credits":[{"usage":0.09736317263681592,"unit":"credit"}]}""");
        await Info(peer, "A", End);
        await Info(peer, "A", """{"kind":"context_usage","usagePercentage":2.1,"breakdown":{"memory":{"tokens":1.3,"percent":10}}}""");
        await Info(peer, "A", """{"kind":"session_usage","credits":[{"unit":"credit","usage":1},{"usage":-3}]}""");
        await peer.OpenAsync(client);
        await Assert.That(events is [KiroTurn,
            KiroContextUsage { UsagePercentage: 1.2, SummarizationThreshold: 80, Breakdown: { Memory.Tokens: 0,
                Tools.Tokens: 4960, BuiltinTools.Tokens: 4960, YourPrompts.Tokens: 40, KiroResponses.Tokens: 110 } },
            KiroTurn { Phase: KiroTurnPhase.CompletionReported, Completion: { RequestIds: ["r1", "r2"], PromptTurnSummaries:
                [{ Usage: 0.0410876807628524m, Unit: "credit", UnitPlural: "credits", UsedTools: ["read"] },
                 { Usage: 0, Unit: "future", UsedTools: null }] } },
            KiroSessionUsage { Credits: [{ Usage: 0.09736317263681592m }] },
            KiroTurn { Phase: KiroTurnPhase.Ended, Completion.Status: "success" },
            KiroContextUsage { UsagePercentage: 2.1, Breakdown.Memory: null }, KiroSessionUsage { Credits: null },
            SessionOpened]).IsTrue();
    }
}
