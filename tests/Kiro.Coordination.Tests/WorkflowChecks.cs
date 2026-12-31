using System.Text.Json;
using Acp.Kiro;
using static Coordination.Evidence;

namespace Coordination;

internal static class WorkflowChecks
{
    public const string Agent = "sdk-echo";
    public const string Recipe = "sdk-check";
    public const string Step = "echo";

    public static void Pending(string parent, KiroWorkflowRun state, KiroWorkflowNode root)
    {
        Require(state.ParentSessionId == parent && state.WorkflowName == Recipe && state.Status == "running" &&
            root is { Type: "sequence", Status: "pending", Children: [{ NodeId: Step, Type: "step", Status: "pending",
                AgentName: Agent, WorkerSessionId: null, Children: null or [] }] }, "unexpected workflow plan");
    }

    public static void Completed(string parent, string workflow, string marker, KiroWorkflowInspection inspection,
        KiroWorkflowLifecycle[] reports)
    {
        Require(inspection.State.ParentSessionId == parent && inspection.State.WorkflowId == workflow &&
            inspection.State.WorkflowName == Recipe && inspection.State.Status == "completed" &&
            inspection.Root is { Type: "sequence", Status: "completed", Children: [{ Type: "step", NodeId: Step,
                AgentName: Agent, Status: "completed", WorkerSessionId: not null, Children: null or [] }] }, "unconfirmed completed state");
        var worker = inspection.Root.Children![0].WorkerSessionId;
        Require(worker != parent && reports.All(r => r.WorkflowId == workflow && r.ParentSessionId == parent),
            "mismatched workflow scope");
        // A step can be reported before the worker ID is available. Reject a second, conflicting binding.
        var starts = reports.OfType<KiroWorkflowNodeStarted>().ToArray();
        Require(starts.Any(s => s.WorkerSessionId == worker) && starts.All(s =>
            s is { NodeId: Step, Type: "step", AgentName: null or Agent } &&
            (s.WorkerSessionId == null || s.WorkerSessionId == worker)), "missing or conflicting worker");
        Require(reports.OfType<KiroWorkflowRunStarted>().ToArray() is [{ WorkflowName: Recipe }] &&
            reports.OfType<KiroWorkflowRunCompleted>().ToArray() is [{ Status: "completed" }] &&
            reports.OfType<KiroWorkflowNodeCompleted>().ToArray() is [{ NodeId: Step, Status: "completed" } node] &&
            node.Fields.TryGetProperty("capturedOutput", out var output) && Matches(output, marker),
            "missing or mismatched workflow events");
        Require(inspection.State.Fields.TryGetProperty("capturedOutputs", out var outputs) &&
            outputs.ValueKind == JsonValueKind.Object && outputs.TryGetProperty(Step, out var saved) && Matches(saved, marker),
            "missing or mismatched captured output");
    }

    static bool Matches(JsonElement output, string marker) => output.ValueKind == JsonValueKind.String && output.GetString()!.Trim() == marker;
}

public class WorkflowControls
{
    [Test]
    public async Task Only_the_expected_single_pending_step_can_pass_preflight()
    {
        var state = new KiroWorkflowRun("w", "p", WorkflowChecks.Recipe, "running", default);
        var step = new KiroWorkflowNode("echo", "step", "pending", null, JsonElement.Parse("""{"agentName":"sdk-echo"}"""));
        var root = new KiroWorkflowNode("root", "sequence", "pending", [step], default);
        WorkflowChecks.Pending("p", state, root);
        await Assert.That(() => WorkflowChecks.Pending("other", state, root)).Throws<CheckFailed>();
        await Assert.That(() => WorkflowChecks.Pending("p", state, root with { Children = [step, step] })).Throws<CheckFailed>();
        await Assert.That(() => WorkflowChecks.Pending("p", state, root with { Children = [step with { Fields = default }] })).Throws<CheckFailed>();
    }

    [Test]
    public async Task A_terminal_event_or_snapshot_alone_does_not_prove_the_expected_step_completed()
    {
        var state = new KiroWorkflowRun("w", "p", WorkflowChecks.Recipe, "completed",
            JsonElement.Parse("""{"capturedOutputs":{"echo":"ok"}}"""));
        var step = new KiroWorkflowNode("echo", "step", "completed", null,
            JsonElement.Parse("""{"agentName":"sdk-echo","sessionId":"child"}"""));
        var inspect = new KiroWorkflowInspection(state, new("root", "sequence", "completed", [step], default), default);
        var start = new KiroWorkflowRunStarted("p", "w", WorkflowChecks.Recipe, default);
        var worker = new KiroWorkflowNodeStarted("p", "w", "echo", "step", step.Fields);
        var done = new KiroWorkflowNodeCompleted("p", "w", "echo", "completed", JsonElement.Parse("""{"capturedOutput":"ok"}"""));
        var end = new KiroWorkflowRunCompleted("p", "w", "completed", default);
        void Check(params KiroWorkflowLifecycle[] reports) => WorkflowChecks.Completed("p", "w", "ok", inspect, reports);
        Check(start, worker with { Fields = JsonElement.Parse("{}") }, worker, done, end);
        var conflict = worker with { Fields = JsonElement.Parse("""{"sessionId":"other"}""") };
        await Assert.That(() => Check(start, worker, conflict, done, end)).Throws<CheckFailed>();
        await Assert.That(() => Check(end)).Throws<CheckFailed>();
        await Assert.That(() => Check(start, worker, done with { Fields = JsonElement.Parse("{}") }, end)).Throws<CheckFailed>();
        await Assert.That(() => Check(start, conflict, done, end)).Throws<CheckFailed>();
        await Assert.That(() => WorkflowChecks.Completed("p", "w", "other", inspect, [start, worker, done, end])).Throws<CheckFailed>();
        await Assert.That(() => Check(start, worker, done, end with { ParentSessionId = "foreign" })).Throws<CheckFailed>();
        await Assert.That(() => Check(start, worker, done, end with { Status = "paused" })).Throws<CheckFailed>();
        await Assert.That(() => Check(start, worker, done, end, end)).Throws<CheckFailed>();
    }
}
