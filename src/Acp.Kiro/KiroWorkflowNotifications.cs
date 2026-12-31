using System.Text.Json;
using static Acp.Kiro.KiroWorkflowFields;

namespace Acp.Kiro;

/// <summary>One observation with its original parameters, not an RPC result, permission or unique execution.</summary>
public closed record KiroWorkflowNotification(JsonElement Fields);

/// <summary>Catalog changes are scoped to a session, not to a parent/workflow pair.</summary>
public sealed record KiroWorkflowRecipesChanged(string SessionId, IReadOnlyList<KiroWorkflowRecipe> Recipes, JsonElement Fields)
    : KiroWorkflowNotification(Fields)
{
    public IReadOnlyList<string>? WorkspacePaths => Strings(Fields.Field("workspacePaths"));
}

public closed record KiroWorkflowLifecycle(string ParentSessionId, string WorkflowId, JsonElement Fields)
    : KiroWorkflowNotification(Fields)
{
    public int? StepsCompleted => Count(Fields, "stepsCompleted");
    public int? StepsTotal => Count(Fields, "stepsTotal");
    public string? CurrentNodeId => NonBlank(Fields, "currentNodeId");
    public bool? WaitingOnWatch => Fields.Flag("waitingOnWatch");
}

public sealed record KiroWorkflowRunStarted(string ParentSessionId, string WorkflowId, string WorkflowName, JsonElement Fields)
    : KiroWorkflowLifecycle(ParentSessionId, WorkflowId, Fields);

/// <summary>Status can be paused, failed or aborted as well as completed.</summary>
public sealed record KiroWorkflowRunCompleted(string ParentSessionId, string WorkflowId, string Status, JsonElement Fields)
    : KiroWorkflowLifecycle(ParentSessionId, WorkflowId, Fields)
{
    public IReadOnlyList<KiroUsageAmount>? Credits => KiroUsage.Amounts(Fields.Field("credits"));
}

public sealed record KiroWorkflowPaused(string ParentSessionId, string WorkflowId, string PauseReason, JsonElement Fields)
    : KiroWorkflowLifecycle(ParentSessionId, WorkflowId, Fields);

public sealed record KiroWorkflowStepsQueued(string ParentSessionId, string WorkflowId, JsonElement Fields)
    : KiroWorkflowLifecycle(ParentSessionId, WorkflowId, Fields);

public sealed record KiroWorkflowLoopIteration(string ParentSessionId, string WorkflowId, string LoopId,
    int Iteration, bool StopConditionMet, JsonElement Fields) : KiroWorkflowLifecycle(ParentSessionId, WorkflowId, Fields);

public closed record KiroWorkflowNodeEvent(string ParentSessionId, string WorkflowId, string NodeId, JsonElement Fields)
    : KiroWorkflowLifecycle(ParentSessionId, WorkflowId, Fields)
{
    public IReadOnlyList<string>? NodePath => Strings(Fields.Field("nodePath"));
}

/// <summary>Multiple starts can describe the same node. A later start may report its worker session.</summary>
public sealed record KiroWorkflowNodeStarted(string ParentSessionId, string WorkflowId, string NodeId,
    string Type, JsonElement Fields) : KiroWorkflowNodeEvent(ParentSessionId, WorkflowId, NodeId, Fields)
{
    public string? WorkerSessionId => Type == "step" ? NonBlank(Fields, "sessionId") : null;
    public string? AgentName => Fields.Text("agentName");
    public string? BranchId => NonBlank(Fields, "branchId");
    public int? Iteration => Count(Fields, "iteration");
}

public sealed record KiroWorkflowNodeCompleted(string ParentSessionId, string WorkflowId, string NodeId,
    string Status, JsonElement Fields) : KiroWorkflowNodeEvent(ParentSessionId, WorkflowId, NodeId, Fields)
{
    public string? FailureReason => Fields.Text("failureReason");
    public IReadOnlyList<KiroUsageAmount>? Credits => KiroUsage.Amounts(Fields.Field("credits"));
}

public sealed record KiroWorkflowNodePaused(string ParentSessionId, string WorkflowId, string NodeId,
    string Reason, JsonElement Fields) : KiroWorkflowNodeEvent(ParentSessionId, WorkflowId, NodeId, Fields);

public sealed record KiroWorkflowWatchPoll(string ParentSessionId, string WorkflowId, string NodeId,
    string Outcome, JsonElement Fields) : KiroWorkflowNodeEvent(ParentSessionId, WorkflowId, NodeId, Fields)
{
    public DateTimeOffset? At => Fields.Field("at") is { ValueKind: JsonValueKind.String } value &&
        value.TryGetDateTimeOffset(out var time) ? time : null;
}

public static class KiroWorkflowNotifications
{
    /// <summary>Project one notification without tracking state. Unknown methods and malformed reports remain raw.</summary>
    public static KiroWorkflowNotification? GetKiroWorkflowNotification(this ExtensionNotification notification)
    {
        var data = notification.Params;
        if (notification.Method == "_kiro/workflow/recipes_changed")
            return NonBlank(data, "sessionId") is string session && Rows(data.Field("recipes"), KiroWorkflowRecipe.Parse) is { } recipes
                ? new KiroWorkflowRecipesChanged(session, recipes, data) : null;
        if (NonBlank(data, "parentSessionId") is not string parent || NonBlank(data, "workflowId") is not string workflow)
            return null;
        var node = NonBlank(data, "nodeId");
        return notification.Method switch
        {
            "_kiro/workflow/run_start" when NonBlank(data, "workflowName") is string name =>
                new KiroWorkflowRunStarted(parent, workflow, name, data),
            "_kiro/workflow/run_complete" when NonBlank(data, "status") is string status =>
                new KiroWorkflowRunCompleted(parent, workflow, status, data),
            "_kiro/workflow/paused" when data.Text("pauseReason") is string reason =>
                new KiroWorkflowPaused(parent, workflow, reason, data),
            "_kiro/workflow/steps_queued" => new KiroWorkflowStepsQueued(parent, workflow, data),
            "_kiro/workflow/loop_iteration" when NonBlank(data, "loopId") is string loop &&
                Count(data, "iteration") is int iteration && data.Flag("stopConditionMet") is bool stop =>
                new KiroWorkflowLoopIteration(parent, workflow, loop, iteration, stop, data),
            "_kiro/workflow/node_start" when node != null && NonBlank(data, "type") is string type =>
                new KiroWorkflowNodeStarted(parent, workflow, node, type, data),
            "_kiro/workflow/node_complete" when node != null && NonBlank(data, "status") is string status =>
                new KiroWorkflowNodeCompleted(parent, workflow, node, status, data),
            "_kiro/workflow/node_paused" when node != null && data.Text("reason") is string reason =>
                new KiroWorkflowNodePaused(parent, workflow, node, reason, data),
            "_kiro/workflow/watch_poll" when node != null && NonBlank(data, "outcome") is string outcome =>
                new KiroWorkflowWatchPoll(parent, workflow, node, outcome, data),
            _ => null
        };
    }
}
