using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class PermissionContextTests
{
    const string Started = """
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"t","kind":"execute","status":"pending","title":"Shell","rawInput":{"command":"echo one"}}}}
        """;
    const string Permission = """
        {"jsonrpc":"2.0","id":"ask","method":"session/request_permission","params":{"sessionId":"s","toolCall":{"toolCallId":"t","title":"Preview only"},"_meta":{"kiro":{"toolId":"run_command","command":"summary","requester":{"sessionId":"child"},"consent":{"capability":"shell","resource":"echo","askType":"implicit","workspaceRoot":"/example"}}},"options":[{"optionId":"yes","name":"Allow once","kind":"allow_once"}]}}
        """;

    static async Task AskAsync(ScriptedAgent peer)
    {
        await peer.SendAsync(Permission);
        var reply = await peer.ReceiveAsync();
        await Assert.That(reply.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString())
            .IsEqualTo("cancelled");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_changed_or_completed_tool_invalidates_an_outstanding_decision_even_for_a_stub(bool hasInvocation)
    {
        await using var peer = new ScriptedAgent();
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var choose = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (_, ct) => { asked.SetResult(ct); return new(choose.Task); }
        });
        var session = await peer.OpenAsync(client);
        var turn = session.PromptAsync("Test", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        if (hasInvocation) await peer.SendAsync(Started);
        await peer.SendAsync(Permission);
        var consent = await asked.Task.WaitAsync(peer.Deadline);
        await peer.SendAsync(hasInvocation
            ? Started.Replace("echo one", "echo two")
            : """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed"}}}""");
        var reply = await peer.ReceiveAsync();
        await Assert.That(consent.IsCancellationRequested).IsTrue();
        await Assert.That(reply.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
        choose.SetResult("yes");
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await turn;
        await peer.OpenAsync(client, "next"); // No second, late reply.
    }

    [Test]
    public async Task A_live_edit_can_move_from_in_progress_to_pending_for_approval_after_load()
    {
        // Reproduce Kiro CLI 3.14.0's status order. An in_progress update doesn't mean
        // that the host has already granted permission or that the file changed.
        const string edit = """
            {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"t","kind":"edit","title":"Replace","status":"in_progress","rawInput":{"path":"Label.cs"}}}}
            """;
        const string pending = """
            {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"pending"}}}
            """;
        await using var peer = new ScriptedAgent();
        PermissionContext? seen = null;
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, _) =>
            {
                seen = context;
                return ValueTask.FromResult<string?>("once");
            }
        }, loadSession: true);
        var loading = client.LoadSessionAsync("s", Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await peer.SendAsync(edit.Replace("Label.cs", "History.cs"));
        await peer.ReplyAsync(load, "{}");
        var session = await loading;
        var turn = session.PromptAsync("Continue", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync(edit);
        await peer.SendAsync(pending);
        await peer.SendAsync("""
            {"jsonrpc":"2.0","id":"approve","method":"session/request_permission","params":{"sessionId":"s","toolCall":{"toolCallId":"t","title":"Replace"},"_meta":{"kiro":{"toolId":"str_replace","requester":{"sessionId":"s"},"consent":{"capability":"fs_write","resource":"Label.cs","askType":"implicit","workspaceRoot":"/example"}}},"options":[{"optionId":"once","kind":"allow_once","name":"Once"}]}}
            """);
        var decision = await peer.ReceiveAsync();
        await Assert.That(decision.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()).IsEqualTo("once");
        await peer.SendAsync(pending.Replace("pending", "completed"));
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await Assert.That(await turn is [SessionNotification { Update: ToolCall { Status: "in_progress" } },
            SessionNotification { Update: ToolCallUpdateNotification { Status: "pending" } },
            SessionNotification { Update: ToolCallUpdateNotification { Status: "completed" } }, PromptResponse]).IsTrue();
        await Assert.That(seen!.Request.ToolCall.RawInput).IsNull();
        await Assert.That(seen.Invocation!.RawInput!.Value.GetProperty("path").GetString()).IsEqualTo("Label.cs");
        await Assert.That(seen.Request.GetKiroPermission() is
            { ToolId: "str_replace", Consent: { Capability: "fs_write", Resource: "Label.cs" } }).IsTrue();
    }

    [Test]
    [Arguments("completed")]
    [Arguments("failed")]
    public async Task Terminal_calls_and_previous_turns_do_not_supply_permission_context(string status)
    {
        await using var peer = new ScriptedAgent();
        var seen = new List<PermissionContext>();
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, _) =>
            {
                seen.Add(context);
                return ValueTask.FromResult<string?>(null);
            }
        });
        var session = await peer.OpenAsync(client);
        var first = session.PromptAsync("First", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync(Started);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","rawInput":null}}}""");
        await AskAsync(peer);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"STATUS"}}}""".Replace("STATUS", status));
        await AskAsync(peer);
        await peer.SendAsync(Started);
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await first;
        var second = session.PromptAsync("Second", peer.Deadline).ToArrayAsync().AsTask();
        var next = await peer.ReceiveAsync("session/prompt");
        await AskAsync(peer);
        await peer.ReplyAsync(next, """{"stopReason":"end_turn"}""");
        await second;
        await Assert.That(seen is [{ Invocation: { RawInput: null } }, { Invocation: null }, { Invocation: null }]).IsTrue();
    }

    [Test]
    public async Task Stub_receives_matching_live_input_not_the_title_or_another_sessions_tool()
    {
        await using var peer = new ScriptedAgent();
        var seen = new List<PermissionContext>();
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (context, _) =>
            {
                seen.Add(context);
                return ValueTask.FromResult<string?>(null);
            }
        });
        var session = await peer.OpenAsync(client);
        var turn = session.PromptAsync("Test", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync(Started);
        await peer.SendAsync(Started.Replace("\"s\"", "\"other\"").Replace("echo one", "echo other"));
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"in_progress"}}}""");
        await AskAsync(peer);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","rawInput":{"command":"echo two"}}}}""");
        await AskAsync(peer);
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await turn;
        await Assert.That(seen.Count).IsEqualTo(2);
        await Assert.That(seen[0].Request.ToolCall.RawInput).IsNull();
        await Assert.That(seen[0].Invocation is { Kind: "execute", Status: "in_progress" }).IsTrue();
        await Assert.That(seen[0].Invocation!.RawInput!.Value.GetProperty("command").GetString()).IsEqualTo("echo one");
        await Assert.That(seen[1].Invocation!.RawInput!.Value.GetProperty("command").GetString()).IsEqualTo("echo two");
        await Assert.That(seen[0].Request.GetKiroPermission() is
            { ToolId: "run_command", RequesterSessionId: "child", Command: "summary",
                Consent: { Capability: "shell", Resource: "echo", AskType: "implicit", WorkspaceRoot: "/example" } }).IsTrue();
    }
}
