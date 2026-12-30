using Acp.Protocol;

namespace Acp.Tests;

public class CallbackTests
{
    [Test]
    [Arguments("s", "one", "selected")]
    [Arguments("s", "not-offered", "cancelled")]
    [Arguments("wrong-session", "one", "cancelled")]
    public async Task Only_an_offered_permission_for_the_active_session_can_be_selected(
        string sessionId, string selection, string expected)
    {
        await using var peer = new ScriptedAgent();
        RequestPermissionRequest? seen = null;
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, _) =>
            {
                seen = context.Request;
                return ValueTask.FromResult<string?>(selection);
            }
        });
        var session = await peer.OpenAsync(client);
        var result = session.PromptAsync("Test", peer.Deadline).SingleAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        const string permission = """
            {"jsonrpc":"2.0","method":"session/request_permission","id":"q","params":{"sessionId":"SESSION","toolCall":{"toolCallId":"t"},"options":[{"optionId":"one","name":"Yes","kind":"allow_once"}],"_meta":{"kiro":{"toolId":"str_replace"}}}}
            """;
        await peer.SendAsync(permission.Replace("SESSION", sessionId));
        var reply = await peer.ReceiveAsync();
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await result;
        await Assert.That(reply.GetProperty("id").GetString()).IsEqualTo("q");
        var choice = reply.GetProperty("result").GetProperty("outcome");
        await Assert.That(choice.GetProperty("outcome").GetString()).IsEqualTo(expected);
        if (expected == "selected") await Assert.That(choice.GetProperty("optionId").GetString()).IsEqualTo("one");
        else await Assert.That(choice.TryGetProperty("optionId", out _)).IsFalse();
        if (sessionId != "s") await Assert.That(seen).IsNull();
        else await Assert.That(seen!.Meta!.Value.GetProperty("kiro").GetProperty("toolId").GetString()).IsEqualTo("str_replace");
    }

    [Test]
    public async Task Disconnect_after_an_update_does_not_invent_success_or_retry()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        await using var events = session.PromptAsync("Do something", peer.Deadline).GetAsyncEnumerator();
        var one = events.MoveNextAsync().AsTask();
        await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"future_kind","detail":42}}}""");
        peer.Disconnect();
        await Assert.That(await one).IsTrue();
        await Assert.That(events.Current is SessionNotification { Update: UnknownSessionUpdate }).IsTrue();
        await Assert.That(async () => await events.MoveNextAsync()).Throws<EndOfStreamException>();
        await Assert.That(async () => await client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline)).Throws<IOException>();
    }

    [Test]
    public async Task Unsupported_request_gets_method_not_found_without_ending_the_turn()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        var result = session.PromptAsync("Test", peer.Deadline).SingleAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_vendor/unknown","id":"a","params":{}}""");
        var error = await peer.ReceiveAsync();
        await peer.ReplyAsync(prompt, """{"stopReason":"refusal"}""");
        await Assert.That(error.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
        await Assert.That(await result is PromptResponse { StopReason: "refusal" }).IsTrue();
    }
}
