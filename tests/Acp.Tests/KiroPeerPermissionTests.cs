using Acp.Kiro;

namespace Acp.Tests;

public class KiroPeerPermissionTests
{
    const string Start = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"turn_start","turnId":"wake","executionId":"exec"}}}}}""";
    const string Tool = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"tool_call","toolCallId":"t","title":"Send Message","kind":"other","status":"in_progress","rawInput":{"sessionId":"C","message":"30 days","severity":"warning"}}}}""";
    const string Ask = """{"jsonrpc":"2.0","id":7,"method":"session/request_permission","params":{"sessionId":"B","toolCall":{"toolCallId":"t","status":"pending"},"options":[{"optionId":"always","kind":"allow_always","name":"Always"},{"optionId":"once","kind":"allow_once","name":"Once"}],"_meta":{"kiro":{"askKind":"tool_call_approval","toolId":"send_message","requester":{"sessionId":"B"},"sendMessage":{"recipient":{"sessionId":"C","location":"local"},"message":"30 days"},"consent":{"capability":"sessions","resource":"message/local/C","workspaceRoot":"/sample"}}}}}""";

    static async Task ExpectCancelled(ScriptedAgent peer, string ask = Ask)
    {
        await peer.SendAsync(ask);
        var reply = await peer.ReceiveAsync();
        await Assert.That(reply.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
    }

    [Test]
    public async Task A_wake_never_inherits_an_ordinary_prompt_handler()
    {
        await using var peer = new ScriptedAgent();
        int calls = 0;
        await using var client = await peer.ConnectAsync(new()
        {
            RequestPermissionAsync = (_, _) => { calls++; return ValueTask.FromResult<string?>("always"); }
        });
        await peer.OpenAsync(client, "B");
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        await ExpectCancelled(peer);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task Opt_in_reviews_only_the_exact_live_local_relay_and_never_chooses_a_persistent_option()
    {
        await using var peer = new ScriptedAgent();
        var seen = new List<KiroPeerApproval>();
        await using var client = await peer.ConnectAsync(new()
        {
            AgentTurnPermissions = new KiroPeerPermissions((approval, _) =>
            {
                seen.Add(approval);
                return ValueTask.FromResult(approval.Send == new KiroPeerRequest("B", "C", "30 days", KiroMessageSeverity.Warning)
                    && approval.Context.Request.GetKiroPermission()?.Consent?.WorkspaceRoot == "/sample");
            })
        });
        await peer.OpenAsync(client, "B");
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        foreach (var invalid in new[] { Ask.Replace("\"local\"", "\"cloud\""), Ask.Replace("message/local/C", "message/local/D"),
            Ask.Replace("30 days", "7 days"), Ask.Replace("allow_once", "reject_once"), Ask.Replace("allow_always", "allow_once"),
            Ask.Replace("send_message", "run_command"), Ask.Replace("tool_call_approval", "other"),
            Ask.Replace("\"askKind\":", "\"executionId\":\"different\",\"askKind\":"),
            Ask.Replace("\"recipient\":", "\"recipients\":[],\"recipient\":"), Ask.Replace("\"requester\":", "\"replay\":true,\"requester\":") })
            await ExpectCancelled(peer, invalid);
        await peer.SendAsync(Ask);
        var answer = await peer.ReceiveAsync();
        await Assert.That(answer.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()).IsEqualTo("once");
        await peer.SendAsync(Tool.Replace("30 days", "7 days"));
        await ExpectCancelled(peer, Ask.Replace("30 days", "7 days"));
        await Assert.That(seen is [{ Turn: { TurnId: "wake", ExecutionId: "exec" }, Context.Invocation.ToolCallId: "t" },
            { Send.Message: "7 days" }]).IsTrue();
    }

    [Test]
    public async Task Unknown_sessions_load_history_explicit_replay_and_unmatched_calls_never_open_an_approval()
    {
        await using var peer = new ScriptedAgent();
        int calls = 0;
        await using var client = await peer.ConnectAsync(new()
        {
            AgentTurnPermissions = new KiroPeerPermissions((_, _) => { calls++; return ValueTask.FromResult(true); })
        }, loadSession: true);
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        await ExpectCancelled(peer);
        await peer.OpenAsync(client, "B");
        var loading = client.LoadSessionAsync("B", Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        await ExpectCancelled(peer);
        await peer.ReplyAsync(load, "{}");
        var session = await loading;
        await ExpectCancelled(peer);
        await peer.SendAsync(Start.Replace("\"turnId\":", "\"replay\":true,\"turnId\":"));
        await peer.SendAsync(Tool);
        await ExpectCancelled(peer);
        await peer.SendAsync(Start);
        await ExpectCancelled(peer);
        await peer.SendAsync(Tool.Replace("\"rawInput\":", "\"_meta\":{\"kiro\":{\"replay\":true}},\"rawInput\":"));
        await ExpectCancelled(peer);
        var sending = session.PromptAsync("client", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        await ExpectCancelled(peer);
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await sending;
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("turn_completion")]
    [Arguments("turn_end")]
    [Arguments("tool_change")]
    [Arguments("execution_change")]
    [Arguments("removed")]
    [Arguments("reload")]
    public async Task A_late_approval_cannot_cross_the_scope_that_raised_it(string boundary)
    {
        await using var peer = new ScriptedAgent();
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(new()
        {
            AgentTurnPermissions = new KiroPeerPermissions((_, ct) => { asked.SetResult(ct); return new(approval.Task); })
        }, loadSession: true);
        await peer.OpenAsync(client, "B");
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        await peer.SendAsync(Ask);
        var token = await asked.Task.WaitAsync(peer.Deadline);
        await peer.OpenAsync(client, "unrelated");
        await Assert.That(token.IsCancellationRequested).IsFalse();
        if (boundary == "reload")
        {
            var loading = client.LoadSessionAsync("B", Environment.CurrentDirectory, peer.Deadline);
            var first = await peer.ReceiveAsync();
            var second = await peer.ReceiveAsync();
            var (request, answer) = first.TryGetProperty("method", out _) ? (first, second) : (second, first);
            await Assert.That(answer.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
            await peer.ReplyAsync(request, "{}");
            await loading;
        }
        else
        {
            await peer.SendAsync(boundary switch
            {
                "tool_change" => Tool.Replace("30 days", "7 days"),
                "execution_change" => Start.Replace("turn_start", "focus_update").Replace("\"exec\"", "\"different\""),
                "removed" => """{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"deleted":["B"]}}""",
                _ => Start.Replace("turn_start", boundary)
            });
            var answer = await peer.ReceiveAsync();
            await Assert.That(answer.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
        }
        await Assert.That(token.IsCancellationRequested).IsTrue();
        approval.SetResult(true);
        await peer.OpenAsync(client, "fence");
    }
}
