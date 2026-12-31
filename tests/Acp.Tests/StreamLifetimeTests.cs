using Acp.Protocol;

namespace Acp.Tests;

public class StreamLifetimeTests
{
    static Task Chunk(ScriptedAgent peer, int n) => peer.SendAsync($$$$$"""
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"{{{{{n}}}}}"}}}}
        """);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Paused_stream_keeps_256_updates_and_fails_the_connection_on_257(bool overflow)
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        var sibling = await peer.OpenAsync(client, "other");
        await using var stream = session.PromptAsync("stream", peer.Deadline).GetAsyncEnumerator();
        var first = stream.MoveNextAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Chunk(peer, 0);
        await Assert.That(await first).IsTrue();
        await Assert.That(stream.Current is SessionNotification { SessionId: "s",
            Update: AgentMessageChunk { Content: TextContent { Text: "0" } } }).IsTrue();
        // No MoveNext is pending: all subsequent updates must fit in the bounded queue.
        for (int n = 1; n <= 256; n++) await Chunk(peer, n);
        await peer.OpenAsync(client, "at-capacity");
        if (overflow)
        {
            var other = sibling.PromptAsync("pending", peer.Deadline).SingleAsync().AsTask();
            await peer.ReceiveAsync("session/prompt");
            await Chunk(peer, 257);
            await Assert.That(async () => await other.WaitAsync(peer.Deadline)).Throws<IOException>();
        }
        else
        {
            await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
            await peer.OpenAsync(client, "after-reply");
        }
        for (int n = 1; n <= 256; n++)
        {
            await Assert.That(await stream.MoveNextAsync()).IsTrue();
            if (stream.Current is not SessionNotification { SessionId: "s", Update: AgentMessageChunk { Content: TextContent text } })
                throw new InvalidDataException($"Missing buffered update {n}");
            await Assert.That(text.Text).IsEqualTo(n.ToString());
        }
        if (overflow)
            await Assert.That(async () => await stream.MoveNextAsync()).Throws<IOException>();
        else
        {
            await Assert.That(await stream.MoveNextAsync()).IsTrue();
            await Assert.That(stream.Current is PromptResponse { StopReason: "end_turn" }).IsTrue();
            await Assert.That(await stream.MoveNextAsync()).IsFalse();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Breaking_enumeration_cancels_and_drains_before_reuse(bool rpcError)
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        async Task ConsumeOne()
        {
            await foreach (var item in session.PromptAsync("stream", peer.Deadline))
            {
                await Assert.That(item is SessionNotification { Update: AgentMessageChunk { Content: TextContent { Text: "1" } } }).IsTrue();
                break;
            }
        }
        var exiting = ConsumeOne();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Chunk(peer, 1);
        var cancel = await peer.ReceiveAsync("session/cancel");
        await Assert.That(cancel.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("s");
        await Assert.That(cancel.TryGetProperty("id", out _)).IsFalse();
        await Assert.That(async () => await session.PromptAsync("busy", peer.Deadline).SingleAsync()).Throws<InvalidOperationException>();
        if (rpcError)
            await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id")}}},"error":{"code":-32001,"message":"cancelled"}}""");
        else await peer.ReplyAsync(prompt, """{"stopReason":"cancelled"}""");
        await exiting.WaitAsync(peer.Deadline);
        var next = session.PromptAsync("next", peer.Deadline).SingleAsync().AsTask();
        await peer.ReplyAsync(await peer.ReceiveAsync("session/prompt"), """{"stopReason":"end_turn"}""");
        await Assert.That(await next is PromptResponse { StopReason: "end_turn" }).IsTrue();
    }

    [Test]
    public async Task Missing_cancel_reply_ends_the_connection_and_faults_other_work()
    {
        // Exercise the real three-second drain grace. The independent watchdog must not cause the cancellation.
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var peer = new ScriptedAgent();
        var ended = new TaskCompletionSource<ConnectionEnded>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(new() { OnEvent = e => { if (e is ConnectionEnded end) ended.TrySetResult(end); } });
        var a = await peer.OpenAsync(client, "a");
        var b = await peer.OpenAsync(client, "b");
        using var stop = new CancellationTokenSource();
        var first = a.PromptAsync("cancel", stop.Token).SingleAsync().AsTask();
        await peer.ReceiveAsync("session/prompt");
        var other = b.PromptAsync("pending").SingleAsync().AsTask();
        await peer.ReceiveAsync("session/prompt");
        await stop.CancelAsync();
        var cancel = await peer.ReceiveAsync("session/cancel");
        await Assert.That(cancel.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("a");
        await peer.OpenAsync(client, "during-drain");
        var end = await ended.Task.WaitAsync(watchdog.Token);
        await Assert.That(end.Error is OperationCanceledException).IsTrue();
        await Assert.That(async () => await first.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
        await Assert.That(async () => await other.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
        await Assert.That(async () => await client.CreateSessionAsync(Environment.CurrentDirectory, watchdog.Token)).Throws<IOException>();
    }
}
