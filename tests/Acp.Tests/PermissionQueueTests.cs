using System.Collections.Concurrent;
using System.Text.Json;

namespace Acp.Tests;

public class PermissionQueueTests
{
    const string End = """{"stopReason":"end_turn"}""";
    const string Once = """{"optionId":"once","name":"Allow","kind":"allow_once"}""";
    static Task Ask(ScriptedAgent peer, int id, string session = "s", string options = Once) => peer.SendAsync($$$"""
        {"jsonrpc":"2.0","id":{{{id}}},"method":"session/request_permission","params":{"sessionId":"{{{session}}}","toolCall":{"toolCallId":"t{{{id}}}"},"options":[{{{options}}}]}}
        """);

    static async Task Check(JsonElement reply, int id, bool allowed)
    {
        await Assert.That(reply.GetProperty("id").GetInt32()).IsEqualTo(id);
        var expected = JsonElement.Parse(allowed
            ? """{"outcome":{"outcome":"selected","optionId":"once"}}"""
            : """{"outcome":{"outcome":"cancelled"}}""");
        var result = reply.GetProperty("result");
        await Assert.That(result.GetProperty("outcome").GetProperty("outcome").GetString())
            .IsEqualTo(allowed ? "selected" : "cancelled");
        await Assert.That(JsonElement.DeepEquals(result, expected)).IsTrue();
    }

    [Test]
    public async Task Ambiguous_option_ids_never_reach_host_policy()
    {
        await using var peer = new ScriptedAgent();
        var seen = new ConcurrentQueue<string>();
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, _) =>
            {
                seen.Enqueue(context.Request.ToolCall.ToolCallId);
                return ValueTask.FromResult<string?>("once");
            }
        });
        var session = await peer.OpenAsync(client);
        var sending = session.PromptAsync("ask", peer.Deadline).SingleAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        const string persistent = """{"optionId":"once","name":"Always","kind":"allow_always"}""";
        await Ask(peer, 1, options: persistent + "," + Once);
        await Check(await peer.ReceiveAsync(), 1, false);
        await Ask(peer, 2, options: persistent.Replace("once", "always") + "," + Once);
        await Check(await peer.ReceiveAsync(), 2, true);
        await Assert.That(seen.ToArray() is ["t2"]).IsTrue();
        await peer.ReplyAsync(prompt, End);
        await sending;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Pending_limit_is_64_across_sessions_and_retired_slots_are_reusable(bool overflow)
    {
        await using var peer = new ScriptedAgent();
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new ConcurrentQueue<string>();
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, token) =>
            {
                callbacks.Enqueue(context.Request.ToolCall.ToolCallId);
                asked.TrySetResult(token);
                return new(release.Task);
            }
        });
        var a = await peer.OpenAsync(client);
        var b = await peer.OpenAsync(client, "other");
        var first = a.PromptAsync("queue", peer.Deadline).SingleAsync().AsTask();
        var one = await peer.ReceiveAsync("session/prompt");
        var second = b.PromptAsync("other", peer.Deadline).SingleAsync().AsTask();
        var two = await peer.ReceiveAsync("session/prompt");
        await Ask(peer, 1);
        var lifetime = await asked.Task.WaitAsync(peer.Deadline);
        for (int i = 2; i <= 64; i++) await Ask(peer, i);
        await peer.OpenAsync(client, "at-capacity");
        await Assert.That(callbacks.ToArray() is ["t1"]).IsTrue();
        if (overflow)
        {
            await Ask(peer, 65, "other");
            await Assert.That(async () => await first.WaitAsync(peer.Deadline)).Throws<IOException>();
            await Assert.That(async () => await second.WaitAsync(peer.Deadline)).Throws<IOException>();
            await client.DisposeAsync(); // Join the decision queue before inspecting cancellation.
            await Assert.That(lifetime.IsCancellationRequested).IsTrue();
            await Assert.That(callbacks.ToArray() is ["t1"]).IsTrue();
            return;
        }
        release.SetResult("once");
        for (int i = 1; i <= 64; i++) await Check(await peer.ReceiveAsync(), i, true);
        await Ask(peer, 65, "other");
        await Check(await peer.ReceiveAsync(), 65, true);
        await Assert.That(callbacks.SequenceEqual(Enumerable.Range(1, 65).Select(i => $"t{i}"))).IsTrue();
        await peer.ReplyAsync(two, End);
        await peer.ReplyAsync(one, End);
        await Task.WhenAll(first, second);
    }

    [Test]
    public async Task Revoking_a_queued_tool_skips_only_its_decision_in_fifo_order()
    {
        await using var peer = new ScriptedAgent();
        var seen = new ConcurrentQueue<string>();
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, _) =>
            {
                seen.Enqueue(context.Request.ToolCall.ToolCallId);
                asked.TrySetResult();
                return new(release.Task);
            }
        });
        var session = await peer.OpenAsync(client);
        var turn = session.PromptAsync("ask", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Ask(peer, 1);
        await asked.Task.WaitAsync(peer.Deadline);
        await Ask(peer, 2);
        await Ask(peer, 3);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"t2","status":"cancelled"}}}""");
        await peer.OpenAsync(client, "fence");
        await Assert.That(seen.ToArray() is ["t1"]).IsTrue();
        release.SetResult("once");
        await Check(await peer.ReceiveAsync(), 1, true);
        await Check(await peer.ReceiveAsync(), 2, false);
        await Check(await peer.ReceiveAsync(), 3, true);
        await Assert.That(seen.ToArray() is ["t1", "t3"]).IsTrue();
        await peer.ReplyAsync(prompt, End);
        await turn;
    }

    [Test]
    public async Task Cancellation_revokes_active_and_queued_decisions_before_the_prompt_reply()
    {
        await using var peer = new ScriptedAgent();
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<string>();
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, token) =>
            {
                seen.Enqueue(context.Request.ToolCall.ToolCallId);
                asked.TrySetResult(token);
                return new(decision.Task);
            }
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
        var session = await peer.OpenAsync(client);
        var turn = session.PromptAsync("ask", stop.Token).SingleAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Ask(peer, 1);
        var lifetime = await asked.Task.WaitAsync(peer.Deadline);
        await Ask(peer, 2);
        await peer.OpenAsync(client, "queued");
        await stop.CancelAsync();
        await Assert.That(lifetime.IsCancellationRequested).IsTrue();
        decision.SetResult("once");
        // The cancel notification and the two reverse replies share the writer; only the replies are FIFO.
        var frames = new[] { await peer.ReceiveAsync(), await peer.ReceiveAsync(), await peer.ReceiveAsync() };
        var cancel = frames.Single(f => f.TryGetProperty("method", out _));
        await Assert.That(cancel.GetProperty("method").GetString()).IsEqualTo("session/cancel");
        await Assert.That(cancel.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("s");
        var replies = frames.Where(f => f.TryGetProperty("id", out _)).ToArray();
        await Check(replies[0], 1, false);
        await Check(replies[1], 2, false);
        await Assert.That(seen.ToArray() is ["t1"]).IsTrue();
        await peer.ReplyAsync(prompt, """{"stopReason":"cancelled"}""");
        await Assert.That(async () => await turn).Throws<OperationCanceledException>();
        await peer.OpenAsync(client, "no-late-reply");
    }
}
