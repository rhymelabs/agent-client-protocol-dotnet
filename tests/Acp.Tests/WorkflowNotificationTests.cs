using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class WorkflowNotificationTests
{
    [Test]
    public async Task Repeated_starts_reveal_a_worker_without_reassigning_the_parent_or_deduplicating_history()
    {
        await using var peer = new ScriptedAgent();
        var raw = new List<ExtensionNotification>();
        var legacy = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(legacy.Add);
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = item => { if (item is ExtensionNotification note) raw.Add(note); monitor.Observe(item); }
        }, loadSession: true);
        var loading = client.LoadSessionAsync("parent", Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        const string start = """{"jsonrpc":"2.0","method":"_kiro/workflow/node_start","params":{"parentSessionId":"parent","workflowId":"flow","nodeId":"n","type":"step","branchId":"left","nodePath":["group","n"],"currentNodeId":"other"}}""";
        const string worker = """{"jsonrpc":"2.0","method":"_kiro/workflow/node_start","params":{"parentSessionId":"parent","workflowId":"flow","nodeId":"n","type":"step","sessionId":"worker","agentName":"builder","iteration":2,"future":7}}""";
        await peer.SendAsync(start);
        await peer.SendAsync(worker);
        await peer.SendAsync(worker);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/workflow/node_complete","params":{"parentSessionId":"parent","workflowId":"flow","nodeId":"n","status":"failed","failureReason":"stopped"}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/workflow/run_complete","params":{"parentSessionId":"parent","workflowId":"flow","status":"paused","credits":[{"usage":0.5,"unit":"credit"}]}}""");
        await peer.ReplyAsync(load, "{}");
        await loading;

        var reports = raw.Select(r => r.GetKiroWorkflowNotification()).ToArray();
        await Assert.That(reports is [
            KiroWorkflowNodeStarted { ParentSessionId: "parent", WorkflowId: "flow", WorkerSessionId: null,
                NodeId: "n", NodePath: ["group", "n"], BranchId: "left", CurrentNodeId: "other" },
            KiroWorkflowNodeStarted { WorkerSessionId: "worker", AgentName: "builder", Iteration: 2 },
            KiroWorkflowNodeStarted { WorkerSessionId: "worker" },
            KiroWorkflowNodeCompleted { Status: "failed", FailureReason: "stopped", Credits: null },
            KiroWorkflowRunCompleted { Status: "paused", Credits: [{ Usage: 0.5m }] }]).IsTrue();
        await Assert.That(reports[1]!.Fields.GetProperty("future").GetInt32()).IsEqualTo(7);
        await Assert.That(legacy.Count(e => e is KiroWorkflowEvent)).IsEqualTo(5);
    }

    [Test]
    public async Task Recipe_push_is_session_scoped_and_reverse_requests_are_not_notifications()
    {
        await using var peer = new ScriptedAgent();
        var reports = new List<KiroWorkflowNotification?>();
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = item => { if (item is ExtensionNotification note) reports.Add(note.GetKiroWorkflowNotification()); }
        });
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/workflow/recipes_changed","params":{"sessionId":"catalog","workspacePaths":["workspace"],"recipes":[{"name":"draft","source":"local","builtIn":false,"validationError":"invalid"}]}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":8,"method":"_kiro/workflow/recipes_changed","params":{"sessionId":"catalog","recipes":[]}}""");
        await Assert.That((await peer.ReceiveAsync()).GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
        await Assert.That(reports is [KiroWorkflowRecipesChanged { SessionId: "catalog", WorkspacePaths: ["workspace"],
            Recipes: [{ Name: "draft", Source: "local", BuiltIn: false, ValidationError: "invalid" }] }]).IsTrue();
    }

    [Test]
    public async Task Run_node_loop_and_watch_reports_use_distinct_fields_and_preserve_unknown_statuses()
    {
        static KiroWorkflowNotification? Report(string method, string fields) =>
            new ExtensionNotification("_kiro/workflow/" + method,
                JsonElement.Parse("""{"parentSessionId":"p","workflowId":"w",""" + fields[1..])).GetKiroWorkflowNotification();
        await Assert.That(Report("run_start", """{"workflowName":"build","stepsCompleted":0,"stepsTotal":2,"waitingOnWatch":false}""")
            is KiroWorkflowRunStarted { WorkflowName: "build", StepsCompleted: 0, StepsTotal: 2, WaitingOnWatch: false }).IsTrue();
        await Assert.That(Report("paused", """{"pauseReason":"limit"}""") is KiroWorkflowPaused { PauseReason: "limit" }).IsTrue();
        await Assert.That(Report("node_paused", """{"nodeId":"n","reason":"wait"}""") is KiroWorkflowNodePaused { Reason: "wait" }).IsTrue();
        await Assert.That(Report("loop_iteration", """{"loopId":"l","iteration":3,"stopConditionMet":false}""")
            is KiroWorkflowLoopIteration { LoopId: "l", Iteration: 3, StopConditionMet: false }).IsTrue();
        await Assert.That(Report("watch_poll", """{"nodeId":"watch","outcome":"idle","at":"2026-01-01T00:00:00Z"}""")
            is KiroWorkflowWatchPoll { Outcome: "idle", At.Year: 2026 }).IsTrue();
        await Assert.That(Report("node_start", """{"nodeId":"n","type":"future","sessionId":"s"}""")
            is KiroWorkflowNodeStarted { Type: "future", WorkerSessionId: null }).IsTrue();
        await Assert.That(Report("steps_queued", """{"future":1}""") is KiroWorkflowStepsQueued).IsTrue();
        await Assert.That(Report("run_complete", """{"status":"future","stepsTotal":-4,"credits":[{}]}""")
            is KiroWorkflowRunCompleted { Status: "future", StepsTotal: null, Credits: null }).IsTrue();
    }

    [Test]
    public async Task Unknown_and_incomplete_frames_never_gain_a_typed_identity()
    {
        const string ids = """{"parentSessionId":"p","workflowId":"w","nodeId":"n","status":"failed"}""";
        foreach (var (method, data) in new[]
        {
            ("node_failed", ids), ("run_complete/extra", ids), ("node_start", ids), ("run_complete", "null"),
            ("run_complete", """{"parentSessionId":" ","workflowId":"w","status":"aborted"}"""),
            ("run_complete", """{"sessionId":"worker","workflowId":"w","status":"completed"}"""),
            ("node_start", """{"parentSessionId":"p","workflowId":"w","currentNodeId":"n","type":"step"}"""),
            ("loop_iteration", """{"parentSessionId":"p","workflowId":"w","loopId":"l","iteration":-1,"stopConditionMet":true}"""),
            ("recipes_changed", """{"sessionId":"s","recipes":[{}]}"""), ("recipes_changed", ids)
        })
            await Assert.That(new ExtensionNotification("_kiro/workflow/" + method, JsonElement.Parse(data))
                .GetKiroWorkflowNotification()).IsNull();
    }
}
