using Acp.Kiro;
using Acp.Tests;

namespace Coordination;

public class CoordinationControls
{
    const string Start = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"turn_start","turnId":"w"}}}}}""";
    const string Tool = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"tool_call","toolCallId":"t","title":"Send Message","status":"pending","rawInput":{"sessionId":"C","message":"TEST","severity":"info"}}}}""";
    const string Ask = """{"jsonrpc":"2.0","id":7,"method":"session/request_permission","params":{"sessionId":"B","toolCall":{"toolCallId":"t","status":"pending"},"options":[{"optionId":"always","kind":"allow_always","name":"Always"},{"optionId":"once","kind":"allow_once","name":"Once"}],"_meta":{"kiro":{"askKind":"tool_call_approval","toolId":"send_message","requester":{"sessionId":"B"},"sendMessage":{"recipient":{"sessionId":"C","location":"local"},"message":"TEST"},"consent":{"capability":"sessions","resource":"message/local/C","askType":"implicit","workspaceRoot":"/sample"}}}}}""";

    [Test]
    [Arguments("Not authorized to target session 'C'.", true)]
    [Arguments("The user rejected this tool call.", false)]
    [Arguments("Another process owns this session.", false)]
    public async Task Untrusted_control_requires_explicit_target_denial_without_a_host_decision(string detail, bool expected)
    {
        using var run = new Trial("/sample", _ => { });
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(run.Options());
        var session = await peer.OpenAsync(client, "B");
        var sending = run.Prompt(session.PromptAsync("send TEST", peer.Deadline));
        var prompt = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"failed","rawOutput":{"message":"Failed to send message: REASON"}}}}""".Replace("REASON", detail));
        await peer.SendAsync(Start.Replace("turn_start", "turn_end").Replace("\"turnId\":", "\"stopReason\":\"end_turn\",\"turnId\":"));
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await sending;
        var send = new KiroPeerRequest("B", "C", "TEST");
        if (expected) Evidence.TargetDenied(send, run.Since(0));
        else await Assert.That(() => Evidence.TargetDenied(send, run.Since(0))).Throws<CheckFailed>();
    }

    [Test]
    public async Task A_prompt_can_disclose_only_the_bundled_skill_once_and_cannot_save_policy()
    {
        await using var peer = new ScriptedAgent();
        var review = new Review("/sample") { SkillSession = "B" };
        await using var client = await peer.ConnectAsync(review.Options);
        var session = await peer.OpenAsync(client, "B");
        var sending = session.PromptAsync("activate", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        const string skill = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"tool_call","toolCallId":"t","title":"Load skill: conductor","status":"pending","rawInput":{"id":"skill::conductor"}}}}""";
        const string ask = """{"jsonrpc":"2.0","id":8,"method":"session/request_permission","params":{"sessionId":"B","toolCall":{"toolCallId":"t"},"options":[{"optionId":"one","kind":"allow_once","name":"Allow"}],"_meta":{"kiro":{"askKind":"tool_call_approval","toolId":"disclose_context","requester":{"sessionId":"B"},"consent":{"capability":"skill","resource":"conductor","askType":"implicit","workspaceRoot":"/sample"}}}}}""";
        async Task Question(string tool, string request, string expected)
        {
            await peer.SendAsync(tool);
            await peer.SendAsync(request);
            var outcome = (await peer.ReceiveAsync()).GetProperty("result").GetProperty("outcome");
            await Assert.That(outcome.GetProperty("outcome").GetString()).IsEqualTo(expected);
        }
        await Question(skill.Replace("skill::conductor", "skill::other"), ask, "cancelled");
        await Question(skill, ask.Replace("disclose_context", "fs_write"), "cancelled");
        await Question(skill, ask, "selected");
        await Question(skill, ask, "cancelled");
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await sending;
    }

    [Test]
    public async Task The_wake_limit_spans_connections_but_does_not_count_load_history()
    {
        using var run = new Trial("/sample", _ => { });
        for (int process = 0; process < 2; process++)
        {
            await using var peer = new ScriptedAgent();
            await using var client = await peer.ConnectAsync(run.Options());
            for (int n = 0; n < 12; n++)
            {
                await peer.SendAsync(Start.Replace("\"turnId\":", "\"replay\":true,\"turnId\":"));
                var start = Start.Replace("\"w\"", $"\"{n}\"");
                await peer.SendAsync(start);
                await peer.SendAsync(start.Replace("turn_start", "turn_end"));
            }
            await peer.OpenAsync(client, "fence");
            await Assert.That(run.Token.IsCancellationRequested).IsEqualTo(process == 1);
        }
    }

    [Test]
    [Arguments("completed", "ok", true)]
    [Arguments("completed", "none", false)]
    [Arguments("completed", "wrong", false)]
    [Arguments("failed", "none", true)]
    [Arguments("failed", "ok", false)]
    public async Task An_approved_tool_is_not_a_receipt_and_silence_is_not_a_rejection(string status, string notice, bool pass)
    {
        await using var peer = new ScriptedAgent();
        bool denied = status == "failed";
        var hop = new Hop(new("B", "C", "TEST"), true, denied);
        var events = new List<object>();
        var monitor = new KiroSessionMonitor(item => events.Add(item.Value!));
        var review = new Review("/sample") { Hops = [hop] };
        await using var client = await peer.ConnectAsync(review.Options with { OnEvent = monitor.Observe });
        await peer.OpenAsync(client, "B");
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        await peer.SendAsync(Ask);
        var answer = (await peer.ReceiveAsync()).GetProperty("result").GetProperty("outcome");
        await Assert.That(answer.GetProperty("outcome").GetString()).IsEqualTo(denied ? "cancelled" : "selected");
        if (notice != "none") await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/session/notify","params":{"sessionId":"C","callerSessionId":"B","notifyId":"n","sender":"peer","message":"TEST"}}""".Replace("TEST", notice == "ok" ? "TEST" : "stale"));
        await peer.SendAsync(denied
            ? """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"failed","rawOutput":{"recipients":[{"sessionId":"C","outcome":"user_rejected"}]}}}}"""
            : """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"B","update":{"sessionUpdate":"tool_call_update","toolCallId":"t","status":"completed","rawOutput":{"sessionId":"C"}}}}""");
        await peer.SendAsync(Start.Replace("turn_start", "turn_end").Replace("\"turnId\":", "\"stopReason\":\"end_turn\",\"turnId\":"));
        await peer.OpenAsync(client, "fence");
        if (pass) Evidence.CheckHop(hop, [.. events]);
        else await Assert.That(() => Evidence.CheckHop(hop, [.. events])).Throws<CheckFailed>();
    }

    [Test]
    [Arguments("/sample", "TEST", true, "selected")]
    [Arguments("/sample", "TEST", false, "cancelled")]
    [Arguments("/elsewhere", "TEST", true, "cancelled")]
    [Arguments("/sample", "different", true, "cancelled")]
    public async Task Only_the_exact_armed_relay_can_be_approved_once(string root, string message, bool unsolicited, string outcome)
    {
        await using var peer = new ScriptedAgent();
        var hop = new Hop(new("B", "C", message), unsolicited);
        var review = new Review(root) { Hops = [hop] };
        await using var client = await peer.ConnectAsync(review.Options);
        await peer.OpenAsync(client, "B");
        await peer.SendAsync(Start);
        await peer.SendAsync(Tool);
        await peer.SendAsync(Ask);
        var answer = (await peer.ReceiveAsync()).GetProperty("result").GetProperty("outcome");
        await Assert.That(answer.GetProperty("outcome").GetString()).IsEqualTo(outcome);
        if (outcome == "selected") await Assert.That(answer.GetProperty("optionId").GetString()).IsEqualTo("once");
        await peer.SendAsync(Ask.Replace("\"id\":7", "\"id\":8"));
        var again = (await peer.ReceiveAsync()).GetProperty("result").GetProperty("outcome");
        await Assert.That(again.GetProperty("outcome").GetString()).IsEqualTo("cancelled");
    }
}
