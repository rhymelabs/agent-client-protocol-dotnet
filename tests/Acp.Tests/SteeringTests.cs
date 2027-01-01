using Acp.Kiro;

namespace Acp.Tests;

public class SteeringTests
{
    const string Queued = """{"kind":"steering_queued","messageId":"m","content":"same"}""";
    const string Injected = """{"kind":"steering_injected","messageId":"m","content":"actual"}""";
    const string Cleared = """{"kind":"steering_cleared","messageIds":["m"]}""";

    static Task Info(ScriptedAgent peer, string fields, string session = "s") => peer.SendAsync(
        """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"SID","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":INFO}}}}"""
            .Replace("SID", session).Replace("INFO", fields));

    [Test]
    public async Task Only_exact_session_and_message_ids_match_across_turn_boundaries_and_each_clear_retires_its_ids()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        await using var client = await peer.ConnectAsync(new() { OnEvent = new KiroSessionMonitor(events.Add).Observe });
        await Info(peer, Queued);
        await Info(peer, Queued.Replace("\"m\"", "\"M\""));
        await Info(peer, Queued, "other");
        await Info(peer, """{"kind":"turn_start","turnId":"t"}""");
        await Info(peer, Injected);
        await Info(peer, Injected);
        await Info(peer, """{"kind":"turn_end","turnId":"t"}""");
        await Info(peer, """{"kind":"steering_cleared","messageIds":["M","unknown","m","m"]}""");
        await Info(peer, Cleared);
        await Info(peer, Injected.Replace("\"m\"", "\"M\""));
        await Info(peer, Injected, "other");
        await peer.OpenAsync(client, "fence");
        await Assert.That(events is [KiroSteeringQueued { SessionId: "s", MessageId: "m", Content: "same" },
            KiroSteeringQueued { MessageId: "M" }, KiroSteeringQueued { SessionId: "other" },
            KiroTurn { Phase: KiroTurnPhase.Started },
            KiroSteeringInjected { MessageId: "m", Content: "actual", MatchedQueue: true, NotifyId: null },
            KiroSteeringInjected { MatchedQueue: false }, KiroTurn { Phase: KiroTurnPhase.Ended },
            KiroSteeringCleared { SessionId: "s", MessageIds: ["M", "unknown", "m", "m"],
                MatchedQueuedMessageIds: ["M"], MatchedInjectedMessageIds: ["m"] },
            KiroSteeringCleared { MatchedQueuedMessageIds: [], MatchedInjectedMessageIds: [] },
            KiroSteeringInjected { MessageId: "M", MatchedQueue: false },
            KiroSteeringInjected { SessionId: "other", MatchedQueue: true }, SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Peer_notice_body_is_not_injected_content_and_notification_identity_is_not_a_queue_key()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        await using var client = await peer.ConnectAsync(new() { OnEvent = new KiroSessionMonitor(events.Add).Observe });
        await Info(peer, Queued);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/session/notify","params":{"sessionId":"s","sender":"peer","callerSessionId":"from","notifyId":"m","message":"notice"}}""");
        await Info(peer, """{"kind":"steering_injected","messageId":"other","content":"same","notificationSeverity":"info","notification":{"kind":"system-notification","notifyId":"m","sender":"peer","callerSessionId":"from","status":"info","bufferOnly":true}}""");
        await Info(peer, """{"kind":"steering_injected","messageId":"m","notificationSeverity":"future","content":"same"}""");
        await Info(peer, """{"kind":"steering_injected","messageId":"unrelated","content":"same","notification":{"sender":"step","notifyId":"another"}}""");
        await Info(peer, """{"kind":"steering_injected","notification":{"sender":"peer","notifyId":"orphan"},"content":"wrapped"}""");
        await peer.OpenAsync(client, "fence");
        await Assert.That(events is [KiroSteeringQueued, KiroSessionNotice { Message: "notice" },
            KiroPeerMessage { Source: KiroPeerMessageSource.Notice, NotifyId: "m", Message: "notice" },
            KiroSteeringInjected { MatchedQueue: false, MessageId: "other", NotifyId: "m", Content: "same",
                NotificationKind: "system-notification", NotificationSeverity: "info", NotificationStatus: "info",
                BufferOnly: true, Sender: "peer", CallerSessionId: "from" },
            KiroSteeringInjected { MatchedQueue: true, Sender: null, NotificationSeverity: "future", Content: "same" },
            KiroSteeringInjected { Sender: "step", MatchedQueue: false },
            KiroSteeringInjected { MessageId: null, MatchedQueue: false },
            KiroPeerMessage { Source: KiroPeerMessageSource.Steering, NotifyId: "orphan", Message: "wrapped" }, SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Load_replay_and_malformed_reports_remain_raw_without_mutating_live_matches()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var reports = new List<KiroSessionInfo>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = item =>
            {
                if (item is SessionUpdateReceived update && update.GetKiroSessionInfo() is { } info) reports.Add(info);
                monitor.Observe(item);
            }
        }, loadSession: true);
        var loading = client.LoadSessionAsync("s", Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await Info(peer, Queued);
        await Info(peer, Injected);
        await Info(peer, Cleared);
        await Info(peer, Queued, "live");
        await peer.ReplyAsync(load, "{}");
        await loading;
        await Info(peer, """{"kind":"steering_queued","messageId":"m","replay":true}""");
        await Info(peer, Injected);
        await Info(peer, """{"kind":"steering_queued","messageId":" "}""", "live");
        await Info(peer, """{"kind":"steering_cleared","messageIds":["m",false],"extra":5}""", "live");
        await Info(peer, """{"kind":"steering_cleared","messageIds":["m"],"replay":true}""", "live");
        await Info(peer, """{"kind":"steering_injected","messageId":"m","replay":true}""", "live");
        await Info(peer, """{"kind":"steering_injected","messageId":"m","content":42,"replayId":"r"}""", "live");
        await peer.OpenAsync(client, "fence");
        await Assert.That(reports.Count).IsEqualTo(11);
        await Assert.That(reports[0] is { IsHistory: true, Scope: UpdateScope.DuringLoad }).IsTrue();
        await Assert.That(reports[7].Fields.GetProperty("extra").GetInt32()).IsEqualTo(5);
        await Assert.That(events is [KiroSteeringQueued { SessionId: "live" }, SessionOpened,
            KiroSteeringInjected { SessionId: "s", MatchedQueue: false },
            KiroSteeringInjected { SessionId: "live", Content: null, MatchedQueue: true }, SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Correlation_retains_only_the_most_recent_distinct_keys()
    {
        await using var peer = new ScriptedAgent();
        var clears = new List<KiroSteeringCleared>();
        var monitor = new KiroSessionMonitor(item => { if (item is KiroSteeringCleared clear) clears.Add(clear); });
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        await Info(peer, Queued);
        for (int i = 0; i < 1023; i++)
            await Info(peer, Queued.Replace("\"m\"", $"\"id{i}\""));
        await Info(peer, Injected); // refresh m before the oldest key is evicted
        await Info(peer, Queued, "other");
        await Info(peer, """{"kind":"steering_cleared","messageIds":["m","id0","id1"]}""");
        await peer.OpenAsync(client, "fence");
        await Assert.That(clears is [{ MatchedQueuedMessageIds: ["id1"], MatchedInjectedMessageIds: ["m"] }]).IsTrue();
    }

    [Test]
    public async Task A_failed_close_preserves_observations_but_closing_or_removing_a_session_forgets_its_keys()
    {
        await using var peer = new ScriptedAgent();
        var injections = new List<KiroSteeringInjected>();
        var monitor = new KiroSessionMonitor(item => { if (item is KiroSteeringInjected injection) injections.Add(injection); });
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, new() { OnEvent = monitor.Observe }, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"), """{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"close":{}}}}""");
        await using var client = await connecting;
        var session = await peer.OpenAsync(client);
        await Info(peer, Queued);
        await Info(peer, Queued, "removed");
        var rejected = session.CloseAsync(peer.Deadline);
        var request = await peer.ReceiveAsync("session/close");
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{request.GetProperty("id").GetInt64()}}},"error":{"code":-32000,"message":"busy"}}""");
        await Assert.That(async () => await rejected).Throws<AcpException>();
        await Info(peer, Injected);
        await Info(peer, Queued);
        var closing = session.CloseAsync(peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/close"), "{}");
        await closing;
        await peer.OpenAsync(client);
        await Info(peer, Injected);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"deleted":["removed"]}}""");
        await Info(peer, Injected, "removed");
        await peer.OpenAsync(client, "fence");
        await Assert.That(injections is [{ MatchedQueue: true }, { SessionId: "s", MatchedQueue: false },
            { SessionId: "removed", MatchedQueue: false }]).IsTrue();
    }
}
