using System.Text.Json;
using System.Text.Json.Nodes;
using static Acp.Kiro.KiroWorkflowFields;

namespace Acp.Kiro;

/// <summary>Path-based creation. The agent resolves the path. Omitted inputs are sent as an empty object.</summary>
public sealed record KiroWorkflowCreateRequest(string ParentSessionId, string WorkflowPath,
    IReadOnlyDictionary<string, string>? Inputs = null, IReadOnlyList<string>? WorkspacePaths = null, string? RunLabel = null)
{
    internal JsonObject Parameters()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ParentSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(WorkflowPath);
        var inputs = new JsonObject();
        if (Inputs != null)
            foreach (var (name, value) in Inputs)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                ArgumentNullException.ThrowIfNull(value);
                inputs.Add(name, value);
            }
        var parameters = new JsonObject
        {
            ["parentSessionId"] = ParentSessionId, ["workflowPath"] = WorkflowPath, ["inputs"] = inputs
        };
        if (WorkspacePaths != null)
        {
            var paths = new JsonArray();
            foreach (var path in WorkspacePaths)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                paths.Add((JsonNode?)path);
            }
            parameters["workspacePaths"] = paths;
        }
        if (RunLabel != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(RunLabel);
            parameters["runLabel"] = RunLabel;
        }
        return parameters;
    }
}

/// <summary>An initial snapshot, not an invocation. Warnings are null when not reported.</summary>
public sealed record KiroWorkflowCreation(KiroWorkflowRun InitialState, KiroWorkflowNode Root,
    IReadOnlyList<string>? Warnings, JsonElement Result);

/// <summary>A reported step association, not an open ACP session or a grant of control.</summary>
public sealed record KiroWorkflowStepSession(string NodeId, IReadOnlyList<string> NodePath, string SessionId, JsonElement Fields);

public sealed record KiroWorkflowLoad(KiroWorkflowRun State, KiroWorkflowNode Root,
    IReadOnlyList<KiroWorkflowStepSession> StepSessions, JsonElement Result);

public static class KiroWorkflowSetup
{
    /// <summary>Create one workflow for the specified parent without invoking it or changing launch settings.</summary>
    public static async Task<KiroWorkflowCreation> CreateKiroWorkflowAsync(this AcpClient client,
        KiroWorkflowCreateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reply = await KiroWorkflows.CallAsync(client, "_kiro/workflow/new", request.Parameters(), cancellationToken)
            .ConfigureAwait(false);
        var (state, root) = KiroWorkflows.ReadState(reply, "initialState");
        if (state.ParentSessionId != request.ParentSessionId)
            throw new InvalidDataException("Kiro returned a different workflow parent.");
        var warnings = reply.Field("warnings");
        return new(state, root, warnings.ValueKind == JsonValueKind.Undefined ? null : Strings(warnings) ??
            throw new InvalidDataException("Kiro returned invalid workflow warnings."), reply);
    }

    /// <summary>Load a workflow. This can replace the resident notification bridge; it does not guarantee delivery.</summary>
    public static async Task<KiroWorkflowLoad> LoadKiroWorkflowAsync(this AcpClient client, string workflowId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        var reply = await KiroWorkflows.CallAsync(client, "_kiro/workflow/load", new() { ["workflowId"] = workflowId },
            cancellationToken).ConfigureAwait(false);
        var (state, root) = KiroWorkflows.ReadState(reply, "state");
        var sessions = Rows(reply.Field("stepSessions"), row => ParseStepSession(row, state)) ??
            throw new InvalidDataException("Kiro returned invalid workflow step sessions.");
        return new(state, root, sessions, reply);
    }

    static KiroWorkflowStepSession? ParseStepSession(JsonElement row, KiroWorkflowRun state) =>
        !KiroWorkflows.ConflictingEcho(row, "workflowId", state.WorkflowId) &&
        !KiroWorkflows.ConflictingEcho(row, "parentSessionId", state.ParentSessionId) &&
        NonBlank(row, "nodeId") is string node && NonBlank(row, "sessionId") is string session &&
        Strings(row.Field("nodePath")) is { Count: > 0 } path && path[^1] == node
            ? new(node, path, session, row) : null;
}
