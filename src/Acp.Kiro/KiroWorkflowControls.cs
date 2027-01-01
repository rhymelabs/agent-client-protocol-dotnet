using System.Text.Json;
using System.Text.Json.Nodes;
using static Acp.Kiro.KiroWorkflowFields;

namespace Acp.Kiro;

/// <summary>An immediate invoke or resume reply, not a completion report.</summary>
public sealed record KiroWorkflowDispatch(string WorkflowId, string Status, JsonElement Result);
public sealed record KiroWorkflowRetry(string WorkflowId, string Status, IReadOnlyList<string> RetriedNodeIds, JsonElement Result);

// These replies do not echo the workflow ID. Correlation is by JSON-RPC ID only.
public sealed record KiroWorkflowPauseReply(bool Paused, JsonElement Result);
public sealed record KiroWorkflowCancelReply(bool Ok, string PreviousStatus, JsonElement Result);

/// <summary>Explicit mutations that can cause billable work, including parent turns. No automatic retries.</summary>
/// <remarks>A missing or invalid reply after dispatch does not mean the operation failed. Reconcile before acting.</remarks>
public static class KiroWorkflowControls
{
    /// <summary>Invoke an existing workflow once. Can start workers and consume credits.</summary>
    public static async Task<KiroWorkflowDispatch> InvokeKiroWorkflowAsync(this AcpClient client, string workflowId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        var reply = await KiroWorkflows.CallAsync(client, "_kiro/workflow/invoke", new() { ["workflowId"] = workflowId },
            cancellationToken).ConfigureAwait(false);
        return new(workflowId, Status(reply, workflowId), reply);
    }

    /// <summary>Request a user-initiated pause. The reply does not establish that workers have stopped.</summary>
    public static async Task<KiroWorkflowPauseReply> PauseKiroWorkflowAsync(this AcpClient client, string workflowId,
        string reason, CancellationToken cancellationToken = default)
    {
        var reply = await KiroWorkflows.CallAsync(client, "_kiro/workflow/pause", UserRequest(workflowId, reason),
            cancellationToken).ConfigureAwait(false);
        if (reply.Flag("paused") is not bool paused) throw new InvalidDataException("Unconfirmed workflow pause.");
        return new(paused, reply);
    }

    /// <summary>Request a user-initiated resume. Can restart billable work.</summary>
    public static async Task<KiroWorkflowDispatch> ResumeKiroWorkflowAsync(this AcpClient client, string workflowId,
        string reason, CancellationToken cancellationToken = default)
    {
        var reply = await KiroWorkflows.CallAsync(client, "_kiro/workflow/resume", UserRequest(workflowId, reason),
            cancellationToken).ConfigureAwait(false);
        return new(workflowId, Status(reply, workflowId), reply);
    }

    /// <summary>Request user-initiated cancellation, not deletion. A completion may wake the parent.</summary>
    public static async Task<KiroWorkflowCancelReply> CancelKiroWorkflowAsync(this AcpClient client, string workflowId,
        string reason, CancellationToken cancellationToken = default)
    {
        var reply = await KiroWorkflows.CallAsync(client, "_kiro/workflow/cancel", UserRequest(workflowId, reason),
            cancellationToken).ConfigureAwait(false);
        if (reply.Flag("ok") is not bool ok || NonBlank(reply, "previousStatus") is not string previous)
            throw new InvalidDataException("Unconfirmed workflow cancellation.");
        return new(ok, previous, reply);
    }

    /// <summary>Explicitly request one node retry. This can repeat side effects and consume credits.</summary>
    public static async Task<KiroWorkflowRetry> RetryKiroWorkflowNodeAsync(this AcpClient client, string workflowId,
        string nodeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        var reply = await KiroWorkflows.CallAsync(client, "_kiro/workflow/retry",
            new() { ["workflowId"] = workflowId, ["nodeId"] = nodeId }, cancellationToken).ConfigureAwait(false);
        if (Strings(reply.Field("retriedNodeIds")) is not { } nodes || !nodes.Contains(nodeId))
            throw new InvalidDataException("Unconfirmed workflow node retry.");
        return new(workflowId, Status(reply, workflowId), nodes, reply);
    }

    static JsonObject UserRequest(string workflowId, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new() { ["workflowId"] = workflowId, ["initiator"] = "user", ["reason"] = reason };
    }

    static string Status(JsonElement reply, string workflowId) =>
        reply.Text("workflowId") == workflowId && NonBlank(reply, "status") is string status
            ? status : throw new InvalidDataException("Unconfirmed workflow dispatch.");
}
