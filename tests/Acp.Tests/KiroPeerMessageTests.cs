using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class KiroPeerMessageTests
{
    const string Catalog = """[{"id":"model","type":"select","name":"Model","currentValue":"m","options":[{"name":"M","value":"m"}]},{"id":"sessionToolsMessaging","type":"select","name":"Messaging","currentValue":"on","options":[{"value":"on","name":"On"},{"value":"off","name":"Off"}]}]""";
    const string Start = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"A","update":{"sessionUpdate":"tool_call","toolCallId":"t","title":"Send Message","status":"in_progress","rawInput":{"sessionId":"B","message":"FYI","severity":"info"}}}}""";
    const string Ask = """{"jsonrpc":"2.0","id":"ask","method":"session/request_permission","params":{"sessionId":"A","toolCall":{"toolCallId":"t"},"options":[{"optionId":"once","name":"Allow","kind":"allow_once"}],"_meta":{"kiro":{"toolId":"send_message","requester":{"sessionId":"A"},"sendMessage":{"recipient":{"sessionId":"B","location":"local"},"message":"FYI"},"consent":{"capability":"sessions","resource":"message/local/B"}}}}}""";
    const string Failure = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"A","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"failed","rawOutput":{"message":"Owned by a different client"}}}}""";
    const string Notice = """{"jsonrpc":"2.0","method":"_kiro/session/notify","params":{"sessionId":"B","callerSessionId":"A","notifyId":"n","sender":"peer","message":"FYI"}}""";
    const string Transcript = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"FYI"},"_meta":{"kiro":{"replay":true,"notification":{"sender":"peer","callerSessionId":"A","notifyId":"n","status":"info"}}}}}}""";

    [Test]
    public async Task An_explicit_model_prompt_and_an_exact_approval_can_still_end_without_a_delivery()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var request = new KiroPeerRequest("A", "B", "FYI");
        PermissionContext? seen = null;
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = new KiroSessionMonitor(events.Add).Observe,
            RequestPermissionAsync = (context, _) =>
            {
                seen = context;
                return ValueTask.FromResult<string?>(request.Matches(context) ? "once" : null);
            }
        });
        var session = await peer.OpenAsync(client, "A");
        await peer.AnnounceAsync("A", Catalog);
        var selection = await session.ConfirmKiroModelAsync("m", cancellationToken: peer.Deadline);
        var sending = selection.PromptPeerMessageAsync(request, peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        var text = prompt.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()!;
        var args = JsonElement.Parse(text.Split('\n').Last());
        await Assert.That(args.GetProperty("sessionId").GetString()).IsEqualTo("B");
        await Assert.That(args.GetProperty("message").GetString()).IsEqualTo("FYI");
        await peer.SendAsync(Start);
        await peer.SendAsync(Ask);
        var approval = await peer.ReceiveAsync();
        await Assert.That(approval.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()).IsEqualTo("once");
        await peer.SendAsync(Failure);
        // A terminal patch repeating the original arguments is not a retry.
        await peer.SendAsync(Start.Replace("\"tool_call\"", "\"tool_call_update\"").Replace("in_progress", "failed"));
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await sending;
        await Assert.That(events is [SessionOpened, KiroPeerSend { Phase: KiroPeerSendPhase.Attempted, RecipientSessionId: "B" },
            KiroPeerSend { Phase: KiroPeerSendPhase.ToolFailed, RecipientOutcome: null }, PromptReplied]).IsTrue();
        await Assert.That((request with { Message = "different" }).Matches(seen!)).IsFalse();
        await Assert.That((request with { Severity = KiroMessageSeverity.Warning }).Matches(seen!)).IsFalse();
        await Assert.That((request with { SenderSessionId = "C" }).Matches(seen!)).IsFalse();
        var extra = JsonElement.Parse("""{"sessionId":"B","sessionIds":["B","C"],"message":"FYI"}""");
        await Assert.That(request.Matches(seen! with { Invocation = seen.Invocation! with { RawInput = extra } })).IsFalse();
        var conflicting = seen.Request with { ToolCall = seen.Request.ToolCall with { RawInput = extra } };
        await Assert.That(request.Matches(seen with { Request = conflicting })).IsFalse();
        await peer.OpenAsync(client, "next");
    }

    [Test]
    public async Task The_proposed_sender_and_current_switch_are_checked_at_enumeration()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client, "A");
        await peer.AnnounceAsync("A", Catalog);
        var selection = await session.ConfirmKiroModelAsync("m", cancellationToken: peer.Deadline);
        await Assert.That(async () => await selection.PromptPeerMessageAsync(new("B", "C", "Hi"), peer.Deadline).ToArrayAsync())
            .Throws<ArgumentException>();
        var stream = selection.PromptPeerMessageAsync(new("A", "B", "Hi"), peer.Deadline);
        await peer.AnnounceAsync("A", Catalog.Replace("\"currentValue\":\"on\"", "\"currentValue\":\"off\""));
        await peer.OpenAsync(client, "fence");
        await Assert.That(async () => await stream.ToArrayAsync()).Throws<KiroSelectionException>();
        await peer.OpenAsync(client, "next");
    }

    [Test]
    public async Task Reports_are_per_sender_and_target_and_failed_last_hop_survives_a_closed_top_level_question()
    {
        await using var peer = new ScriptedAgent();
        var sends = new List<KiroPeerSend>();
        var monitor = new KiroSessionMonitor(item => { if (item is KiroPeerSend send) sends.Add(send); });
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        await peer.SendAsync(Start);
        await peer.SendAsync(Start.Replace("\"B\"", "\"C\"").Replace("\"A\"", "\"B\""));
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"A","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","rawOutput":{"sessionId":"B"}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"upserted":[{"sessionId":"A","description":"No open decisions"}]}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"failed","rawOutput":{"recipients":[{"sessionId":"C","outcome":"user_rejected"}]}}}}""");
        await peer.OpenAsync(client, "fence");
        await Assert.That(sends is [
            { SessionId: "A", RecipientSessionId: "B", Phase: KiroPeerSendPhase.Attempted },
            { SessionId: "B", RecipientSessionId: "C", Phase: KiroPeerSendPhase.Attempted },
            { SessionId: "A", ResultSessionId: "B", Phase: KiroPeerSendPhase.ToolCompleted },
            { SessionId: "B", RecipientSessionId: "C", Phase: KiroPeerSendPhase.ToolFailed, RecipientOutcome: "user_rejected" }]).IsTrue();
    }

    [Test]
    public async Task One_recipient_notice_despite_steering_and_history_but_other_targets_and_unidentified_notices_are_distinct()
    {
        await using var peer = new ScriptedAgent();
        var messages = new List<KiroPeerMessage>();
        var monitor = new KiroSessionMonitor(item => { if (item is KiroPeerMessage message) messages.Add(message); });
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe }, loadSession: true);
        await peer.SendAsync(Notice);
        await peer.SendAsync(Notice);
        await peer.SendAsync(Notice.Replace("\"B\"", "\"C\""));
        await peer.SendAsync(Notice.Replace("\"peer\"", "\"step\""));
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"steering_injected","notification":{"notifyId":"n","sender":"peer"}}}}}}""");
        await peer.SendAsync(Transcript.Replace("\"n\"", "\"history\""));
        KiroPeerMessage? history = null;
        var loading = client.LoadSessionAsync("B", Environment.CurrentDirectory, note => history = KiroPeerMessage.FromTranscript(note), peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await peer.SendAsync(Transcript);
        await peer.ReplyAsync(load, "{}");
        await loading;
        await peer.SendAsync(Notice.Replace("\"notifyId\":\"n\",", ""));
        await peer.SendAsync(Notice.Replace("\"notifyId\":\"n\",", ""));
        await peer.OpenAsync(client, "fence");
        await Assert.That(messages is [{ SessionId: "B", NotifyId: "n" }, { SessionId: "C", NotifyId: "n" },
            { NotifyId: null }, { NotifyId: null }]).IsTrue();
        await Assert.That(history is { Source: KiroPeerMessageSource.Transcript, SessionId: "B", NotifyId: "n", Message: "FYI" }).IsTrue();
    }

    [Test]
    public async Task Duplicate_notices_do_not_refresh_the_oldest_of_1024_recipient_keys()
    {
        var received = new List<string?>();
        var monitor = new KiroSessionMonitor(item => { if (item is KiroPeerMessage message) received.Add(message.NotifyId); });
        void Notify(int id) => monitor.Observe(new ExtensionNotification("_kiro/session/notify",
            JsonElement.Parse(Notice.Replace("\"n\"", $"\"{id}\"")).GetProperty("params")));

        for (int id = 0; id < 1024; id++) Notify(id);
        Notify(0);
        await Assert.That(received.SequenceEqual(Enumerable.Range(0, 1024).Select(id => id.ToString()))).IsTrue();
        Notify(1024); // Only 0 should have been evicted.
        Notify(1);
        Notify(1024);
        Notify(0);
        Notify(0);
        await Assert.That(received.Skip(1024).ToArray() is ["1024", "0"]).IsTrue();
    }

    [Test]
    public async Task Per_target_outcomes_are_matched_by_id_not_position_and_orphans_remain_unknown()
    {
        await using var peer = new ScriptedAgent();
        var sends = new List<KiroPeerSend>();
        var monitor = new KiroSessionMonitor(item => { if (item is KiroPeerSend send) sends.Add(send); });
        await using (var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe }))
        {
            await peer.SendAsync(Start.Replace("\"sessionId\":\"B\"", "\"sessionIds\":[\"B\",\"C\"]"));
            await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"A","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","_meta":{"kiro":{"sendMessage":{"recipients":[{"sessionId":"C","outcome":"new_code"},{"sessionId":"B","outcome":"user_rejected"}]}}}}}}""");
            await peer.SendAsync(Start);
            await peer.OpenAsync(client, "fence");
        }
        await Assert.That(sends is [_, _, { RecipientSessionId: "B", RecipientOutcome: "user_rejected" },
            { RecipientSessionId: "C", RecipientOutcome: "new_code" }, { Phase: KiroPeerSendPhase.Attempted },
            { Phase: KiroPeerSendPhase.ObservationLost, RecipientOutcome: null }]).IsTrue();
    }
}
