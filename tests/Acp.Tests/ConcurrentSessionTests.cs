using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class ConcurrentSessionTests
{
    [Test]
    public async Task Cancel_drain_holds_only_its_session_and_does_not_steal_an_out_of_order_reply()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using var client = await peer.ConnectAsync(new() { OnEvent = events.Add });
        var a = await peer.OpenAsync(client, "A");
        var b = await peer.OpenAsync(client, "B");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
        var first = a.PromptAsync("one", stop.Token).ToArrayAsync().AsTask();
        var one = await peer.ReceiveAsync("session/prompt");
        var second = b.PromptAsync("two", peer.Deadline).ToArrayAsync().AsTask();
        var two = await peer.ReceiveAsync("session/prompt");
        await stop.CancelAsync();
        var cancel = await peer.ReceiveAsync("session/cancel");
        await Assert.That(cancel.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("A");
        await Assert.That(async () => await a.PromptAsync("not yet", peer.Deadline).ToArrayAsync()).Throws<InvalidOperationException>();
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"A","update":{"sessionUpdate":"late"}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"B_SUCCESS"}}}}""");
        await peer.ReplyAsync(two, """{"stopReason":"end_turn"}""");
        await Assert.That(await second is [SessionNotification { SessionId: "B", Update: AgentMessageChunk
            { Content: TextContent { Text: "B_SUCCESS" } } }, PromptResponse { StopReason: "end_turn" }]).IsTrue();
        await Assert.That(first.IsCompleted).IsFalse();
        await peer.ReplyAsync(one, """{"stopReason":"cancelled"}""");
        await Assert.That(async () => await first).Throws<OperationCanceledException>();
        await Assert.That(events is [SessionOpened, SessionOpened,
            SessionUpdateReceived { Notification.SessionId: "A", Scope: UpdateScope.DuringPrompt },
            SessionUpdateReceived { Notification.SessionId: "B", Scope: UpdateScope.DuringPrompt },
            PromptReplied { SessionId: "B" }, PromptReplied { SessionId: "A", Response.StopReason: "cancelled" }]).IsTrue();
    }

    [Test]
    public async Task Identical_tool_ids_and_reverse_request_ids_are_correlated_to_the_right_active_session()
    {
        await using var peer = new ScriptedAgent();
        var seen = new List<PermissionContext>();
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, _) =>
            {
                seen.Add(context);
                return ValueTask.FromResult<string?>(context.Request.SessionId == "B" ? "once" : null);
            }
        });
        var a = await peer.OpenAsync(client, "A");
        var b = await peer.OpenAsync(client, "B");
        var first = a.PromptAsync("one", peer.Deadline).ToArrayAsync().AsTask();
        var one = await peer.ReceiveAsync("session/prompt");
        var second = b.PromptAsync("two", peer.Deadline).ToArrayAsync().AsTask();
        var two = await peer.ReceiveAsync("session/prompt");
        foreach (var id in new[] { "A", "B", "outside" })
            await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"SID","update":{"sessionUpdate":"tool_call","toolCallId":"t","title":"Send","rawInput":{"message":"from SID"}}}}""".Replace("SID", id));
        const string ask = """
            {"jsonrpc":"2.0","id":RPC,"method":"session/request_permission","params":{"sessionId":"SID","toolCall":{"toolCallId":"t"},"options":[{"optionId":"once","name":"Once","kind":"allow_once"}],"_meta":{"kiro":{"toolId":"send_message","sendMessage":{"recipient":{"sessionId":"other","location":"local"},"message":"from SID"}}}}}
            """;
        foreach (var id in new[] { "B", "outside", "A" })
        {
            await peer.SendAsync(ask.Replace("SID", id).Replace("RPC", one.GetProperty("id").GetRawText()));
            var reply = await peer.ReceiveAsync();
            await Assert.That(reply.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString())
                .IsEqualTo(id == "B" ? "selected" : "cancelled");
        }
        await peer.ReplyAsync(two, """{"stopReason":"end_turn"}""");
        await peer.ReplyAsync(one, """{"stopReason":"refusal"}""");
        await Task.WhenAll(first, second);
        await Assert.That(seen.Count).IsEqualTo(2);
        await Assert.That(seen[0].Invocation!.RawInput!.Value.GetProperty("message").GetString()).IsEqualTo("from B");
        await Assert.That(seen[1].Invocation!.RawInput!.Value.GetProperty("message").GetString()).IsEqualTo("from A");
        await Assert.That(seen[0].Request.GetKiroPermission()?.SendMessage is
            { RecipientSessionId: "other", Location: "local", Message: "from B" }).IsTrue();
    }

    [Test]
    public async Task A_pending_approval_does_not_block_B_and_cannot_outlive_As_prompt()
    {
        await using var peer = new ScriptedAgent();
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, ct) =>
            {
                if (context.Request.SessionId == "B") return ValueTask.FromResult<string?>("yes");
                asked.SetResult(ct);
                return new(decision.Task);
            }
        });
        var a = await peer.OpenAsync(client, "A");
        var b = await peer.OpenAsync(client, "B");
        var first = a.PromptAsync("one", peer.Deadline).SingleAsync().AsTask();
        var one = await peer.ReceiveAsync("session/prompt");
        const string ask = """{"jsonrpc":"2.0","id":9,"method":"session/request_permission","params":{"sessionId":"A","toolCall":{"toolCallId":"x"},"options":[{"optionId":"yes","name":"Allow once","kind":"allow_once"}]}}""";
        await peer.SendAsync(ask);
        var consent = await asked.Task.WaitAsync(peer.Deadline);
        var second = b.PromptAsync("two", peer.Deadline).SingleAsync().AsTask();
        var two = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync(ask.Replace("\"A\"", "\"B\"").Replace(":9,", ":10,"));
        var other = await peer.ReceiveAsync();
        await Assert.That(other.GetProperty("id").GetInt32()).IsEqualTo(10);
        await Assert.That(other.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()).IsEqualTo("yes");
        await peer.ReplyAsync(two, """{"stopReason":"end_turn"}""");
        await Assert.That(await second.WaitAsync(peer.Deadline) is PromptResponse { StopReason: "end_turn" }).IsTrue();
        await Assert.That(consent.IsCancellationRequested).IsFalse();
        await peer.ReplyAsync(one, """{"stopReason":"cancelled"}""");
        await first;
        decision.SetResult("yes");
        var answer = await peer.ReceiveAsync();
        await Assert.That(answer.GetProperty("id").GetInt32()).IsEqualTo(9);
        await Assert.That(consent.IsCancellationRequested).IsTrue();
        await Assert.That(answer.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
    }

    [Test]
    public async Task Repeated_overlapping_prompts_route_updates_and_reverse_replies_while_cancellation_rotates()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        AcpSession[] sessions = [await peer.OpenAsync(client, "A"), await peer.OpenAsync(client, "a"),
            await peer.OpenAsync(client, "B"), await peer.OpenAsync(client, "b")];
        string[] reasons = ["end_turn", "max_tokens", "max_turn_requests", "refusal"];
        for (int round = 0; round < 24; round++)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
            int cancelled = round % sessions.Length;
            var turns = sessions.Select((session, i) => session.PromptAsync($"round {round}",
                i == cancelled ? stop.Token : peer.Deadline).ToArrayAsync().AsTask()).ToArray();
            var requests = new Dictionary<string, System.Text.Json.JsonElement>();
            foreach (var _ in sessions)
            {
                var frame = await peer.ReceiveAsync("session/prompt");
                requests.Add(frame.GetProperty("params").GetProperty("sessionId").GetString()!, frame);
            }
            await stop.CancelAsync();
            var cancel = await peer.ReceiveAsync("session/cancel");
            await Assert.That(cancel.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo(sessions[cancelled].Id);
            foreach (var session in sessions)
                await peer.SendAsync($$$$$"""
                    {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{{{session.Id}}}}}","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"{{{{{round}}}}}:{{{{{session.Id}}}}}"}}}}
                    """);
            for (int i = sessions.Length - 1; i >= 0; i--)
            {
                if (i == cancelled) continue;
                var id = sessions[i].Id;
                await peer.ReplyAsync(requests[id], $$"""{"stopReason":"{{reasons[i]}}"}""");
                var events = await turns[i].WaitAsync(peer.Deadline);
                await Assert.That(events is [SessionNotification { SessionId: var target, Update: AgentMessageChunk
                    { Content: TextContent text } }, PromptResponse reply] && target == id && text.Text == $"{round}:{id}" &&
                    reply.StopReason == reasons[i]).IsTrue();
            }
            await peer.ReplyAsync(requests[sessions[cancelled].Id], """{"stopReason":"cancelled"}""");
            await Assert.That(async () => await turns[cancelled]).Throws<OperationCanceledException>();
        }
    }

    [Test]
    public async Task Rpc_error_is_local_but_transport_loss_faults_all_in_flight_requests()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var a = await peer.OpenAsync(client, "a");
        var b = await peer.OpenAsync(client, "b");
        var one = a.PromptAsync("one", peer.Deadline).ToArrayAsync().AsTask();
        await peer.ReceiveAsync("session/prompt");
        var busy = b.SetConfigOptionAsync("flag", true, peer.Deadline);
        var set = await peer.ReceiveAsync("session/set_config_option");
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{set.GetProperty("id").GetInt64()}}},"error":{"code":-32000,"message":"busy"}}""");
        await Assert.That(async () => await busy).Throws<AcpException>();
        await Assert.That(one.IsCompleted).IsFalse();
        var two = b.PromptAsync("two", peer.Deadline).ToArrayAsync().AsTask();
        await peer.ReceiveAsync("session/prompt");
        peer.Disconnect();
        await Assert.That(async () => await one).Throws<EndOfStreamException>();
        await Assert.That(async () => await two).Throws<EndOfStreamException>();
    }
}
