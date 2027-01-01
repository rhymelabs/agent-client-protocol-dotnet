using Acp.Kiro;

namespace Acp.Tests;

public class KiroSessionInfoTests
{
    static Task Info(ScriptedAgent peer, string fields, string session = "s") => peer.SendAsync(
        """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"SID","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":FIELDS}}}}"""
            .Replace("SID", session).Replace("FIELDS", fields));

    const string Ack = """{"kind":"user_message_id_assigned","userMessageId":"m1","future":7}""";
    const string Pending = """{"kind":"pending_interaction","toolCallId":"t","interactionType":"permission","question":"Allow?","options":[{"optionId":"yes"}],"consentRound":2,"_meta":{"kiro":{"askId":"a","askKind":"tool","requester":{"sessionId":"child"}}}}""";
    const string Resolved = """{"kind":"interaction_resolved","toolCallId":"t","consentRound":2,"outcome":"selected","selectedOption":"yes","context":"note","_meta":{"kiro":{"askId":"a"}}}""";
    const string Total = """{"kind":"session_usage","credits":[{"unit":"credit","usage":4}]}""";

    [Test]
    public async Task Sync_can_precede_initialize_and_neither_unknown_states_nor_requests_are_memory_off()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var raw = new List<ExtensionNotification>();
        var monitor = new KiroSessionMonitor(events.Add);
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, new()
        {
            OnEvent = item => { if (item is ExtensionNotification note) raw.Add(note); monitor.Observe(item); }
        }, peer.Deadline);
        var init = await peer.ReceiveAsync("initialize");
        foreach (var state in new[] { "notStarted", "resolving", "off", "future" })
            await peer.SendAsync($$$"""{"jsonrpc":"2.0","method":"_kiro/memory/syncStatus","params":{"state":"{{{state}}}","extra":1}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/memory/syncStatus","params":{"state":false}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/memory/syncStatus","params":{}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/memory/syncStatusChanged","params":{"state":"off"}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":0,"method":"_kiro/memory/syncStatus","params":{"state":"off"}}""");
        await Assert.That((await peer.ReceiveAsync()).GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
        await peer.ReplyAsync(init, """{"protocolVersion":1}""");
        await using var client = await connecting;
        await Assert.That(events is [KiroMemorySyncStatus { State: "notStarted" }, KiroMemorySyncStatus { State: "resolving" },
            KiroMemorySyncStatus { State: "off" }, KiroMemorySyncStatus { State: "future" }]).IsTrue();
        await Assert.That(raw.Count).IsEqualTo(7);
        await Assert.That(raw[2].Params.GetProperty("extra").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task Acknowledgments_preserve_session_scope_and_repetitions_without_starting_or_completing_a_turn()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        var session = await peer.OpenAsync(client);
        var sending = session.PromptAsync("test", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Info(peer, Ack);
        await Info(peer, Ack, "other");
        await Info(peer, Ack);
        await Info(peer, """{"kind":"turn_start","turnId":"t"}""");
        await Info(peer, """{"kind":"display_error","errorType":"failed","message":"error","retryErrorType":"later"}""");
        await Info(peer, """{"kind":"turn_end","turnId":"t"}""");
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        var stream = await sending;
        await Assert.That(stream.Length).IsEqualTo(6);
        await Assert.That(events is [SessionOpened,
            KiroUserMessageIdAssigned { SessionId: "s", UserMessageId: "m1", Scope: UpdateScope.DuringPrompt },
            KiroUserMessageIdAssigned { SessionId: "other", Scope: UpdateScope.OutsidePrompt },
            KiroUserMessageIdAssigned { SessionId: "s" }, KiroTurn { Phase: KiroTurnPhase.Started },
            KiroDisplayError { SessionId: "s", ErrorType: "failed", Message: "error", RetryErrorType: "later" },
            KiroTurn { Phase: KiroTurnPhase.Ended }, PromptReplied]).IsTrue();
    }

    [Test]
    public async Task History_remains_inspectable_without_becoming_live_usage_interaction_or_continuity_changes()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var reports = new List<KiroSessionInfo>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = item =>
            {
                if (item is SessionUpdateReceived update && update.GetKiroSessionInfo() is { } report) reports.Add(report);
                monitor.Observe(item);
            }
        }, loadSession: true);
        var loading = client.LoadSessionAsync("s", Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await Info(peer, """{"kind":"context_usage","breakdown":{"memory":{"tokens":25,"percent":2}}}""");
        await Info(peer, Total);
        await Info(peer, Pending);
        await Info(peer, Ack);
        await Info(peer, Ack, "other");
        await peer.ReplyAsync(load, "{}");
        await loading;
        await Info(peer, """{"kind":"turn_completion","replay":true,"status":"success","promptTurnSummaries":[{"unit":"credit","usage":1}]}""");
        await Info(peer, """{"kind":"context_usage","replay":true,"breakdown":{"memory":{"tokens":26,"percent":2}}}""");
        await Info(peer, """{"kind":"summarization_failed","replay":true,"reason":"error"}""");
        await Info(peer, """{"kind":"interaction_resolved","replay":true,"toolCallId":"t"}""");
        await Info(peer, Total);
        await Info(peer, """{"kind":"summarization_failed","replayId":"also-live","reason":"canceled"}""");
        await peer.OpenAsync(client, "fence");
        await Assert.That(reports[0] is { IsHistory: true, Scope: UpdateScope.DuringLoad, ContextUsage.Breakdown.Memory.Tokens: 25 }).IsTrue();
        await Assert.That(reports[1] is { SessionUsage.Credits: [{ Usage: 4 }], Completion: null }).IsTrue();
        await Assert.That(reports[4].IsHistory).IsFalse();
        await Assert.That(reports[5] is { IsHistory: true, Completion.PromptTurnSummaries: [{ Usage: 1 }] }).IsTrue();
        await Assert.That(reports[6] is { IsHistory: true, ContextUsage.Breakdown.Memory.Tokens: 26 }).IsTrue();
        await Assert.That(events is [KiroUserMessageIdAssigned { SessionId: "other" }, SessionOpened,
            KiroSessionUsage { Credits: [{ Usage: 4 }] }, KiroSummarization { Phase: KiroSummarizationPhase.Failed, Reason: "canceled" }, SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Interaction_mirrors_are_not_permission_requests_and_keep_stale_ask_identity()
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
        var session = await peer.OpenAsync(client);
        var sending = session.PromptAsync("test", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Info(peer, Pending);
        await Info(peer, Pending.Replace("\"a\"", "\"b\""));
        await Info(peer, Resolved);
        await Info(peer, """{"kind":"interaction_resolved","copy":true,"toolCallId":"t","consentRound":-1}""");
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await sending;
        await peer.OpenAsync(client, "fence"); // Any stray response would precede session/new.
        await Assert.That(approvals).IsEqualTo(0);
        await Assert.That(events is [SessionOpened,
            KiroPendingInteraction { Question: "Allow?", Interaction: { SessionId: "s", AskId: "a", AskKind: "tool",
                RequesterSessionId: "child", ConsentRound: 2, ToolCallId: "t" }, Options: not null },
            KiroPendingInteraction { Interaction.AskId: "b" },
            KiroInteractionResolved { Interaction.AskId: "a", Outcome: "selected", SelectedOption: "yes", Context: "note" },
            KiroInteractionResolved { Interaction: { Copy: true, AskId: null, ConsentRound: null } }, PromptReplied, SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Summaries_are_separate_from_messages_and_checkpoint_availability_is_not_a_restore()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        await Info(peer, """{"kind":"summarization_started"}""");
        await Info(peer, """{"kind":"summarization_separator"}""");
        await Info(peer, """{"kind":"summarization_completed","conversationSummary":"condensed","truncated":false}""");
        await Info(peer, """{"kind":"summary_message","content":"derived"}""");
        await Info(peer, """{"kind":"recap","text":"recap"}""");
        await Info(peer, """{"kind":"checkpoint_restore_availability","availability":{"allowed":false,"reason":"busy"}}""");
        await Info(peer, """{"kind":"checkpoint_restore_availability","availability":{"allowed":"true"}}""");
        await peer.OpenAsync(client);
        await Assert.That(events is [KiroSummarization { Phase: KiroSummarizationPhase.Started },
            KiroSummarization { Phase: KiroSummarizationPhase.Separator },
            KiroSummarization { Phase: KiroSummarizationPhase.Completed, ConversationSummary: "condensed", Truncated: false },
            KiroSummaryMessage { Content: "derived" }, KiroRecap { Text: "recap" },
            KiroCheckpointRestoreAvailability { Allowed: false, Reason: "busy" },
            KiroCheckpointRestoreAvailability { Allowed: null }, SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Unknown_kinds_extra_fields_and_malformed_ids_survive_without_false_activities()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var reports = new List<KiroSessionInfo>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = item =>
            {
                if (item is SessionUpdateReceived update && update.GetKiroSessionInfo() is { } report) reports.Add(report);
                monitor.Observe(item);
            }
        });
        await Info(peer, """{"kind":"future_kind","data":{"value":9},"userMessageId":"x"}""");
        await Info(peer, """{"kind":"user_message_id_assigned","userMessageId":" "}""");
        await Info(peer, """{"kind":"user_message_id_assigned","userMessageId":123}""");
        await Info(peer, """{"kind":"user_message_id_assigned"}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"future_tag","_meta":{"kiro":{"kind":"recap"}}}}}""");
        await Info(peer, Ack);
        await peer.OpenAsync(client);
        await Assert.That(reports.Count).IsEqualTo(5);
        await Assert.That(reports[0].Kind).IsEqualTo("future_kind");
        await Assert.That(reports[0].Fields.GetProperty("data").GetProperty("value").GetInt32()).IsEqualTo(9);
        await Assert.That(reports[4].Fields.GetProperty("future").GetInt32()).IsEqualTo(7);
        await Assert.That(events is [KiroUserMessageIdAssigned { UserMessageId: "m1" }, SessionOpened]).IsTrue();
    }
}
