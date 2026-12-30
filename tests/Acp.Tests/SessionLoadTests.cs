using Acp.Protocol;

namespace Acp.Tests;

public class SessionLoadTests
{
    [Test]
    public async Task Missing_capability_prevents_load_without_writing_or_replacing_the_session()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        await Assert.That(async () => await client.LoadSessionAsync("saved", Environment.CurrentDirectory, peer.Deadline))
            .Throws<NotSupportedException>();
        var created = await peer.OpenAsync(client);
        await Assert.That(created.Initial is NewSessionResponse { SessionId: "s" }).IsTrue();
    }

    [Test]
    public async Task Failed_reload_does_not_publish_replayed_configuration_or_authorize_tools()
    {
        await using var peer = new ScriptedAgent();
        int decisions = 0;
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (_, _) =>
            {
                decisions++;
                return ValueTask.FromResult<string?>("yes");
            }
        }, loadSession: true);
        var original = await peer.OpenAsync(client);
        const string plan = """[{"type":"boolean","id":"plan","name":"Plan","currentValue":true}]""";
        await peer.AnnounceAsync(original.Id, plan);
        await original.WaitForConfigOptionAsync("plan", peer.Deadline);
        var loading = client.LoadSessionAsync(original.Id, Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await peer.AnnounceAsync(original.Id, "[]");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/request_permission","id":42,"params":{"sessionId":"s","toolCall":{"toolCallId":"t"},"options":[{"optionId":"yes","name":"Yes","kind":"allow_once"}]}}""");
        var decision = await peer.ReceiveAsync();
        await Assert.That(decision.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
        await Assert.That(decisions).IsEqualTo(0);
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{load.GetProperty("id").GetInt64()}}},"error":{"code":-32001,"message":"not found"}}""");
        await Assert.That(async () => await loading).Throws<AcpException>();
        await Assert.That(original.ConfigOptions is [SessionConfigBoolean { CurrentValue: true }]).IsTrue();
    }

    [Test]
    public async Task Successful_reload_replaces_old_settings_with_replay_and_can_clear_them()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(loadSession: true);
        var original = await peer.OpenAsync(client);
        var loading = client.LoadSessionAsync(original.Id, Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await peer.AnnounceAsync(original.Id, """[{"type":"boolean","id":"plan","name":"Plan","currentValue":true}]""");
        await peer.ReplyAsync(load, "{}");
        var loaded = await loading;
        await Assert.That(loaded.ConfigOptions is [SessionConfigBoolean { CurrentValue: true }]).IsTrue();
        await Assert.That(original.ConfigOptions is [SessionConfigBoolean { CurrentValue: true }]).IsTrue();
        var clearing = client.LoadSessionAsync(original.Id, Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/load"), """{"configOptions":[]}""");
        await clearing;
        await Assert.That(original.ConfigOptions).IsEmpty();
    }

    [Test]
    public async Task Load_replays_only_the_requested_session_before_the_reply_and_continues_on_that_id()
    {
        await using var peer = new ScriptedAgent();
        var all = new List<SessionNotification>();
        await using var client = await peer.ConnectAsync(new() { OnSessionUpdate = all.Add }, loadSession: true);
        var history = new List<SessionNotification>();
        var loading = client.LoadSessionAsync("saved", Environment.CurrentDirectory, history.Add, peer.Deadline);
        var request = await peer.ReceiveAsync("session/load");
        var args = request.GetProperty("params");
        await Assert.That(args.GetProperty("sessionId").GetString()).IsEqualTo("saved");
        await Assert.That(args.GetProperty("cwd").GetString()).IsEqualTo(Environment.CurrentDirectory);
        await Assert.That(args.GetProperty("mcpServers").GetArrayLength()).IsEqualTo(0);
        await Assert.That(args.TryGetProperty("configOptions", out _)).IsFalse();
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"saved","update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"Earlier question"}}}}""");
        await peer.AnnounceAsync("other", "[]");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"saved","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Earlier answer"}}}}""");
        await peer.ReplyAsync(request, """{"configOptions":[{"type":"boolean","id":"plan","name":"Plan","currentValue":true}],"_meta":{"restored":true}}""");
        var session = await loading;
        await Assert.That(session.Id).IsEqualTo("saved");
        await Assert.That(session.Initial is LoadSessionResponse { Meta: not null }).IsTrue();
        await Assert.That(session.ConfigOptions is [SessionConfigBoolean { Id: "plan", CurrentValue: true }]).IsTrue();
        await Assert.That(all.Count).IsEqualTo(3);
        await Assert.That(history is [
            { Update: UserMessageChunk { Content: TextContent { Text: "Earlier question" } } },
            { Update: AgentMessageChunk { Content: TextContent { Text: "Earlier answer" } } }]).IsTrue();

        var next = session.PromptAsync("Continue", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Assert.That(prompt.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("saved");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"saved","update":{"sessionUpdate":"future_event"}}}""");
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await Assert.That(await next is [SessionNotification { Update: UnknownSessionUpdate }, PromptResponse]).IsTrue();
        await Assert.That(history.Count).IsEqualTo(2);
    }
}
