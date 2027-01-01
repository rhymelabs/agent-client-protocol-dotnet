using System.Text.Json;
using System.Text.Json.Nodes;
using static Acp.Kiro.KiroWorkflowFields;

namespace Acp.Kiro;

public sealed record KiroWorkflowRecipeList(IReadOnlyList<KiroWorkflowRecipe> Recipes, JsonElement Result);
public sealed record KiroWorkflowList(IReadOnlyList<KiroWorkflowRun> Runs, JsonElement Result);

/// <summary>A list row or run snapshot. Running does not imply that a step has started.</summary>
public sealed record KiroWorkflowRun(string WorkflowId, string ParentSessionId, string WorkflowName, string Status,
    JsonElement Fields)
{
    internal static KiroWorkflowRun? Parse(JsonElement row) =>
        NonBlank(row, "workflowId") is string workflow && NonBlank(row, "parentSessionId") is string parent &&
        NonBlank(row, "workflowName") is string name && NonBlank(row, "status") is string status
            ? new(workflow, parent, name, status, row) : null;
}

public sealed record KiroWorkflowInspection(KiroWorkflowRun State, KiroWorkflowNode Root, JsonElement Result);

/// <summary>Execution state, distinct from the planned nodes in the raw inspection result.</summary>
public sealed record KiroWorkflowNode(string NodeId, string Type, string Status, IReadOnlyList<KiroWorkflowNode>? Children,
    JsonElement Fields)
{
    public string? WorkerSessionId => Type == "step" ? NonBlank(Fields, "sessionId") : null;
    public string? AgentName => Fields.Text("agentName");
    public int? Iteration => Count(Fields, "iteration");

    internal static KiroWorkflowNode? Parse(JsonElement node)
    {
        if (NonBlank(node, "nodeId") is not string id || NonBlank(node, "type") is not string type ||
            NonBlank(node, "status") is not string status) return null;
        IReadOnlyList<KiroWorkflowNode>? children = null;
        if (node.TryGetProperty("children", out var values) && (children = Rows(values, Parse)) == null) return null;
        return new(id, type, status, children, node);
    }
}

public static class KiroWorkflows
{
    /// <summary>List runs using a session selector. The selector is not a grant or an ownership claim.</summary>
    public static async Task<KiroWorkflowList> ListKiroWorkflowsAsync(this AcpClient client, string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var reply = await CallAsync(client, "_kiro/workflow/list", new() { ["sessionId"] = sessionId }, cancellationToken)
            .ConfigureAwait(false);
        var runs = Rows(reply.Field("runs"), KiroWorkflowRun.Parse) ??
            throw new InvalidDataException("Kiro returned an invalid workflow list.");
        return new(runs, reply);
    }

    /// <summary>Read the session's recipe catalog. Does not load or invoke a recipe.</summary>
    public static async Task<KiroWorkflowRecipeList> ListKiroWorkflowRecipesAsync(this AcpClient client, string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var reply = await CallAsync(client, "_kiro/workflow/listRecipes", new() { ["sessionId"] = sessionId }, cancellationToken)
            .ConfigureAwait(false);
        var recipes = Rows(reply.Field("recipes"), KiroWorkflowRecipe.Parse) ??
            throw new InvalidDataException("Kiro returned an invalid workflow recipe catalog.");
        return new(recipes, reply);
    }

    /// <summary>Inspect one state snapshot without loading the workflow or attaching a notification bridge.</summary>
    public static async Task<KiroWorkflowInspection> InspectKiroWorkflowAsync(this AcpClient client, string workflowId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        var reply = await CallAsync(client, "_kiro/workflow/inspect", new() { ["workflowId"] = workflowId }, cancellationToken)
            .ConfigureAwait(false);
        var (state, root) = ReadState(reply, "state");
        return new(state, root, reply);
    }

    internal static (KiroWorkflowRun State, KiroWorkflowNode Root) ReadState(JsonElement reply, string field)
    {
        // CallAsync checks the request selector. Require both returned workflow IDs even for a new run.
        if (KiroWorkflowRun.Parse(reply.Field(field)) is not { } state || reply.Text("workflowId") != state.WorkflowId ||
            ConflictingEcho(reply, "parentSessionId", state.ParentSessionId) ||
            KiroWorkflowNode.Parse(state.Fields.Field("root")) is not { } root)
            throw new InvalidDataException("Kiro returned invalid or mismatched workflow state.");
        return (state, root);
    }

    internal static async Task<JsonElement> CallAsync(AcpClient client, string method, JsonObject parameters,
        CancellationToken cancellationToken)
    {
        if (!client.Agent.GetKiroCapabilities().ExtensionMethods.Contains(method))
            throw new NotSupportedException($"Kiro did not advertise {method}.");
        var reply = await client.CallExtensionAsync(method, JsonElement.Parse(parameters.ToJsonString()), cancellationToken)
            .ConfigureAwait(false);
        // Some methods return only a status. An explicit conflicting echo is never an acknowledgment.
        var key = parameters.ContainsKey("workflowId") ? "workflowId" :
            parameters.ContainsKey("parentSessionId") ? "parentSessionId" : "sessionId";
        if (ConflictingEcho(reply, key, parameters[key]!.GetValue<string>()))
            throw new InvalidDataException($"Kiro returned a mismatched {key} for {method}.");
        return reply;
    }

    internal static bool ConflictingEcho(JsonElement fields, string key, string expected) =>
        fields.Field(key).ValueKind != JsonValueKind.Undefined && fields.Text(key) != expected;
}
