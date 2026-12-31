using System.IO.Pipelines;
using System.Text.Json;
using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class SteeringCommandTests
{
    const string End = """{"stopReason":"end_turn"}""";
    const string Accepted = """{"queued":true,"messageId":"m","future":1}""";
    const string Clear = """{"cleared":true,"messageIds":["m","other"]}""";

    [Test]
    public async Task Commands_and_observations_do_not_replace_the_prompt_or_its_permission_context()
    {
        await using var peer = new ScriptedAgent();
        var activity = new List<KiroActivity>();
        var asked = new TaskCompletionSource<PermissionContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = new KiroSessionMonitor(activity.Add).Observe,
            RequestPermissionAsync = (context, _) => { asked.SetResult(context); return new(decision.Task); }
        });
        var session = await peer.OpenAsync(client);
        var prompt = session.PromptAsync("go", peer.Deadline).ToArrayAsync().AsTask();
        var request = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"t","title":"Read","rawInput":{"path":"demo"}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":"ask","method":"session/request_permission","params":{"sessionId":"s","toolCall":{"toolCallId":"t"},"options":[{"optionId":"no","name":"No","kind":"reject_once"}]}}""");
        var context = await asked.Task.WaitAsync(peer.Deadline);
        await Assert.That(context.Invocation!.RawInput!.Value.GetProperty("path").GetString()).IsEqualTo("demo");
        var steer = session.SteerKiroAsync("only\nthis", peer.Deadline);
        var command = await peer.ReceiveAsync("_session/steer");
        await Assert.That(JsonElement.DeepEquals(command.GetProperty("params"),
            JsonElement.Parse("""{"sessionId":"s","message":"only\nthis"}"""))).IsTrue();
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"steering_queued","messageId":"m"}}}}}""");
        await peer.ReplyAsync(command, Accepted);
        await Assert.That(await steer is { SessionId: "s", Queued: true, MessageId: "m", Dropped: null } result &&
            result.Result.GetProperty("future").GetInt32() == 1).IsTrue();
        var clear = session.ClearKiroSteeringAsync(peer.Deadline);
        var clearing = await peer.ReceiveAsync("_session/steer/clear");
        await Assert.That(clearing.GetProperty("params").GetRawText()).IsEqualTo("""{"sessionId":"s"}""");
        await peer.ReplyAsync(clearing, Clear);
        await Assert.That(await clear is { Cleared: true, MessageIds: ["m", "other"] }).IsTrue();
        decision.SetResult("no");
        var reply = await peer.ReceiveAsync();
        await Assert.That(reply.GetProperty("id").GetString()).IsEqualTo("ask");
        await Assert.That(reply.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()).IsEqualTo("no");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"steering_cleared","messageIds":["m"]}}}}}""");
        await peer.ReplyAsync(request, End);
        await Assert.That(await prompt is [SessionNotification { Update: ToolCall }, SessionNotification, SessionNotification,
            PromptResponse { StopReason: "end_turn" }]).IsTrue();
        await Assert.That(activity is [SessionOpened, KiroSteeringQueued, KiroSteeringCleared { MatchedQueuedMessageIds: ["m"] }, PromptReplied]).IsTrue();
    }

    [Test]
    public async Task A_late_reply_holds_only_its_session_and_a_drop_never_resubmits()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var a = await peer.OpenAsync(client, "a");
        var b = await peer.OpenAsync(client, "b");
        var first = a.PromptAsync("one", peer.Deadline).SingleAsync().AsTask();
        var one = await peer.ReceiveAsync("session/prompt");
        var steer = a.SteerKiroAsync("change", peer.Deadline);
        var command = await peer.ReceiveAsync("_session/steer");
        await Assert.That(async () => await a.ClearKiroSteeringAsync(peer.Deadline)).Throws<InvalidOperationException>();
        await Assert.That(async () => await b.SteerKiroAsync("wrong", peer.Deadline)).Throws<InvalidOperationException>();
        await peer.ReplyAsync(one, End);
        await first;
        await Assert.That(async () => await a.PromptAsync("too soon", peer.Deadline).SingleAsync()).Throws<InvalidOperationException>();
        var second = b.PromptAsync("two", peer.Deadline).SingleAsync().AsTask();
        var two = await peer.ReceiveAsync("session/prompt");
        var clear = b.ClearKiroSteeringAsync(peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("_session/steer/clear"), """{"cleared":true,"messageIds":[]}""");
        await Assert.That(await clear is { SessionId: "b", MessageIds: [] }).IsTrue();
        await peer.ReplyAsync(two, End);
        await second;
        await peer.ReplyAsync(command, """{"queued":false,"messageId":"m","dropped":"epoch_changed"}""");
        await Assert.That(await steer is { SessionId: "a", Queued: false, Dropped: "epoch_changed" }).IsTrue();
        var next = a.PromptAsync("explicit", peer.Deadline).SingleAsync().AsTask();
        var nextRequest = await peer.ReceiveAsync("session/prompt");
        await Assert.That(nextRequest.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()).IsEqualTo("explicit");
        await peer.ReplyAsync(nextRequest, End);
        await next;
    }

    [Test]
    public async Task Stale_handles_and_invalid_controls_are_rejected_before_dispatch()
    {
        await using var peer = new ScriptedAgent();
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, cancellationToken: peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"), """{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"close":{}}}}""");
        await using var client = await connecting;
        var old = await peer.OpenAsync(client);
        var close = old.CloseAsync(peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/close"), "{}");
        await close;
        var session = await peer.OpenAsync(client);
        var prompt = session.PromptAsync("go", peer.Deadline).SingleAsync().AsTask();
        var request = await peer.ReceiveAsync("session/prompt");
        await Assert.That(async () => await old.SteerKiroAsync("stale", peer.Deadline)).Throws<ObjectDisposedException>();
        foreach (var text in new[] { "  ", "\t\uFEFF [notification/info] text" })
            await Assert.That(async () => await session.SteerKiroAsync(text, peer.Deadline)).Throws<ArgumentException>();
        foreach (var args in new[] { "{}", """{"sessionId":"other"}""", """{"sessionId":"other","sessionId":"s"}""" })
            await Assert.That(async () => await session.CallPromptExtensionAsync("_x", JsonElement.Parse(args), peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await session.CallPromptExtensionAsync("session/close", JsonElement.Parse("""{"sessionId":"s"}"""), peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await session.ClearKiroSteeringAsync(new CancellationToken(true))).Throws<OperationCanceledException>();
        await peer.ReplyAsync(request, End);
        await prompt;
        await Assert.That(async () => await session.ClearKiroSteeringAsync(peer.Deadline)).Throws<InvalidOperationException>();
        await peer.OpenAsync(client, "fence");
    }

    [Test]
    public async Task Unsupported_or_invalid_replies_are_local_failures_not_fallback_prompts()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        var prompt = session.PromptAsync("go", peer.Deadline).SingleAsync().AsTask();
        var request = await peer.ReceiveAsync("session/prompt");
        var unsupported = session.SteerKiroAsync("unsupported", peer.Deadline);
        var id = (await peer.ReceiveAsync("_session/steer")).GetProperty("id");
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32601,"message":"unsupported"}}""");
        var error = await Assert.That(async () => await unsupported).Throws<AcpException>();
        await Assert.That(error!.Code).IsEqualTo(-32601);
        foreach (var result in new[] { "{}", """{"queued":true,"messageId":" "}""", """{"queued":true,"messageId":"m","dropped":"x"}""",
            """{"queued":true,"messageId":"m","sessionId":"foreign"}""" })
        {
            var steering = session.SteerKiroAsync("explicit", peer.Deadline);
            await peer.ReplyAsync(await peer.ReceiveAsync("_session/steer"), result);
            await Assert.That(async () => await steering).Throws<InvalidDataException>();
        }
        var clearing = session.ClearKiroSteeringAsync(peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("_session/steer/clear"), """{"cleared":true,"messageIds":["m",false]}""");
        await Assert.That(async () => await clearing).Throws<InvalidDataException>();
        await peer.ReplyAsync(request, End);
        await prompt;
        await peer.OpenAsync(client, "fence");
    }

    [Test]
    public async Task Prompt_cancellation_disallows_new_steering_during_drain()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
        var prompt = session.PromptAsync("go", stop.Token).SingleAsync().AsTask();
        var request = await peer.ReceiveAsync("session/prompt");
        await stop.CancelAsync();
        await peer.ReceiveAsync("session/cancel");
        await Assert.That(async () => await session.SteerKiroAsync("too late", peer.Deadline)).Throws<InvalidOperationException>();
        await peer.ReplyAsync(request, """{"stopReason":"cancelled"}""");
        await Assert.That(async () => await prompt).Throws<OperationCanceledException>();
        await peer.OpenAsync(client, "fence");
    }

    [Test]
    public async Task Cancelling_a_dispatched_command_ends_the_connection_without_reporting_a_clear()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        await using (var client = await peer.ConnectAsync(new() { OnEvent = new KiroSessionMonitor(events.Add).Observe }))
        {
            var session = await peer.OpenAsync(client);
            var prompt = session.PromptAsync("go", peer.Deadline).SingleAsync().AsTask();
            await peer.ReceiveAsync("session/prompt");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
            var clear = session.ClearKiroSteeringAsync(stop.Token);
            await peer.ReceiveAsync("_session/steer/clear");
            await stop.CancelAsync();
            await Assert.That(async () => await clear).Throws<OperationCanceledException>();
            await Assert.That(async () => await prompt).Throws<OperationCanceledException>();
            await Assert.That(async () => await session.SteerKiroAsync("stale", peer.Deadline)).Throws<IOException>();
        }
        await Assert.That(events is [SessionOpened, ConnectionEnded { Error: OperationCanceledException }]).IsTrue();
    }

    [Test]
    public async Task Prompt_ending_while_steer_waits_for_writer_prevents_stale_dispatch_without_closing_connection()
    {
        await using var peer = new ScriptedAgent();
        // A frame cannot finish flushing until read. Hold the writer with a different session's new request.
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var output = pipe.Writer.AsStream();
        using var reader = new StreamReader(pipe.Reader.AsStream());
        async Task<JsonElement> Read() => JsonElement.Parse((await reader.ReadLineAsync(peer.Deadline))!);
        var connecting = AcpClient.ConnectAsync(peer.Input, output, cancellationToken: peer.Deadline);
        await peer.ReplyAsync(await Read(), """{"protocolVersion":1}""");
        await using var client = await connecting;
        var open = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await Read(), """{"sessionId":"s"}""");
        var session = await open;
        var prompt = session.PromptAsync("go", peer.Deadline).SingleAsync().AsTask();
        var request = await Read();
        var other = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        var steering = session.SteerKiroAsync("late", peer.Deadline);
        await Assert.That(steering.IsCompleted).IsFalse();
        await peer.ReplyAsync(request, End);
        await prompt;
        await peer.ReplyAsync(await Read(), """{"sessionId":"other"}""");
        await other;
        await Assert.That(async () => await steering).Throws<InvalidOperationException>();
        var next = session.PromptAsync("next", peer.Deadline).SingleAsync().AsTask();
        var frame = await Read();
        await Assert.That(frame.GetProperty("method").GetString()).IsEqualTo("session/prompt");
        await peer.ReplyAsync(frame, End);
        await next;
    }
}
