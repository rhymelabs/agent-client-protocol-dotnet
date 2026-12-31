using Acp.Protocol;

namespace Acp.Tests;

public class ClientTests
{
    [Test]
    public async Task Catalog_can_arrive_before_session_new_and_configuration_returns_actual_state()
    {
        await using var peer = new ScriptedAgent();
        var notifications = new List<SessionNotification>();
        await using var client = await peer.ConnectAsync(new() { OnSessionUpdate = notifications.Add });
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        var create = await peer.ReceiveAsync("session/new");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"config_option_update","configOptions":[{"type":"boolean","name":"Plan","id":"plan","currentValue":false}]}}}""");
        await peer.ReplyAsync(create, """{"sessionId":"s"}""");
        var session = await opening;
        await Assert.That(notifications.Single().Update is ConfigOptionUpdate { ConfigOptions: [SessionConfigBoolean { CurrentValue: false }] }).IsTrue();
        var change = session.SetConfigOptionAsync("plan", true, peer.Deadline);
        var request = await peer.ReceiveAsync("session/set_config_option");
        var args = request.GetProperty("params");
        await Assert.That(args.GetProperty("sessionId").GetString()).IsEqualTo("s");
        await Assert.That(args.GetProperty("configId").GetString()).IsEqualTo("plan");
        await Assert.That(args.GetProperty("value").GetBoolean()).IsTrue();
        await peer.ReplyAsync(request, """{"configOptions":[{"type":"boolean","name":"Plan","id":"plan","currentValue":false}]}""");
        await Assert.That((await change).ConfigOptions.Single() is SessionConfigBoolean { CurrentValue: false }).IsTrue();
    }

    [Test]
    public async Task Unhandled_permission_is_cancelled_even_when_ids_overlap()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        var answer = session.PromptAsync("Edit", peer.Deadline).SingleAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        var id = prompt.GetProperty("id").GetInt64();
        await peer.SendAsync($$$"""
            {"jsonrpc":"2.0","method":"session/request_permission","id":{{{id}}},"params":{"sessionId":"s","toolCall":{"toolCallId":"k"},"options":[{"optionId":"y","name":"Yes","kind":"allow_once"}]}}
            """);
        var response = await peer.ReceiveAsync();
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await Assert.That(await answer is PromptResponse).IsTrue();
        await Assert.That(response.GetProperty("id").GetInt64()).IsEqualTo(id);
        await Assert.That(response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
    }

    [Test]
    public async Task Cancellation_drains_the_reply_before_allowing_the_next_turn()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
        var first = session.PromptAsync("One", stop.Token).SingleAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await stop.CancelAsync();
        var cancel = await peer.ReceiveAsync("session/cancel");
        await Assert.That(cancel.TryGetProperty("id", out _)).IsFalse();
        await Assert.That(cancel.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("s");
        await Assert.That(first.IsCompleted).IsFalse();
        await peer.ReplyAsync(prompt, """{"stopReason":"cancelled"}""");
        await Assert.That(async () => await first).Throws<OperationCanceledException>();

        var second = session.PromptAsync("Two", peer.Deadline).SingleAsync().AsTask();
        await peer.ReplyAsync(await peer.ReceiveAsync("session/prompt"), """{"stopReason":"end_turn"}""");
        await Assert.That(await second is PromptResponse { StopReason: "end_turn" }).IsTrue();
    }

    [Test]
    public async Task Final_update_is_delivered_before_completion_even_when_the_consumer_is_paused()
    {
        await using var peer = new ScriptedAgent();
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, cancellationToken: peer.Deadline);
        var init = await peer.ReceiveAsync("initialize");
        await Assert.That(init.GetProperty("params").GetProperty("protocolVersion").GetInt32()).IsEqualTo(1);
        var capabilities = init.GetProperty("params").GetProperty("clientCapabilities");
        await Assert.That(capabilities.GetProperty("session").GetProperty("configOptions").TryGetProperty("boolean", out _)).IsTrue();
        await peer.ReplyAsync(init, """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        await using var client = await connecting;
        await Assert.That(client.Agent.AgentCapabilities?.LoadSession is true).IsTrue();

        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        var create = await peer.ReceiveAsync("session/new");
        var args = create.GetProperty("params");
        await Assert.That(args.GetProperty("cwd").GetString()).IsEqualTo(Environment.CurrentDirectory);
        await Assert.That(args.GetProperty("mcpServers").GetArrayLength()).IsEqualTo(0);
        await peer.ReplyAsync(create, """{"sessionId":"s"}""");
        var session = await opening;
        await using var events = session.PromptAsync("Hello\nthere", peer.Deadline).GetAsyncEnumerator();
        var first = events.MoveNextAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        var block = prompt.GetProperty("params").GetProperty("prompt")[0];
        await Assert.That(block.GetProperty("type").GetString()).IsEqualTo("text");
        await Assert.That(block.GetProperty("text").GetString()).IsEqualTo("Hello\nthere");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"other","update":{"sessionUpdate":"noise"}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"text":"one","type":"text"}}}}""");
        await Assert.That(await first).IsTrue();
        await Assert.That(events.Current is SessionNotification { Update: AgentMessageChunk { Content: TextContent { Text: "one" } } }).IsTrue();
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"two"}}}}""");
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        // Ensure the reader has processed the terminal reply while the consumer is still paused.
        await peer.OpenAsync(client, "fence");
        await Assert.That(await events.MoveNextAsync()).IsTrue();
        await Assert.That(events.Current is SessionNotification { Update: AgentMessageChunk { Content: TextContent { Text: "two" } } }).IsTrue();
        await Assert.That(await events.MoveNextAsync()).IsTrue();
        await Assert.That(events.Current is PromptResponse { StopReason: "end_turn" }).IsTrue();
        await Assert.That(await events.MoveNextAsync()).IsFalse();
    }
}
