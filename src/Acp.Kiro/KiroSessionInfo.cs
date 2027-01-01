using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

/// <summary>Original Kiro session-info fields, including unknown kinds, load history and explicit replay.</summary>
/// <remarks>IsHistory describes delivery, not freshness or authorization. Copy and replayId alone are not replay markers.</remarks>
public sealed record KiroSessionInfo(string SessionId, UpdateScope Scope, JsonElement Fields)
{
    public string? Kind => Fields.Text("kind");
    public bool IsHistory => Scope == UpdateScope.DuringLoad || Fields.Flag("replay") == true;
    public KiroContextUsage? ContextUsage => Kind == "context_usage" ? KiroUsage.Context(SessionId, Fields) : null;
    public KiroSessionUsage? SessionUsage => Kind == "session_usage" ? KiroUsage.Session(SessionId, Fields) : null;
    public KiroTurnCompletion? Completion => Kind == "turn_completion" ? KiroUsage.Completion(Fields) : null;
}

public static class KiroSessionInfoExtensions
{
    /// <summary>Inspect a report on the connection event stream without running the live activity monitor.</summary>
    public static KiroSessionInfo? GetKiroSessionInfo(this SessionUpdateReceived update) =>
        update.Notification.Update is SessionInfoUpdate item &&
        KiroMetadata.From(item) is { ValueKind: JsonValueKind.Object } fields
            ? new(update.Notification.SessionId, update.Scope, fields) : null;
}

/// <summary>Connection-level sync telemetry, possibly before initialization completes. Not proof of memory isolation.</summary>
public sealed record KiroMemorySyncStatus(string State);

/// <summary>Message identity only. Neither a turn start nor proof of which prompt was accepted.</summary>
public sealed record KiroUserMessageIdAssigned(string SessionId, string UserMessageId, UpdateScope Scope);

/// <summary>Agent-reported error for display. Does not complete the RPC or authorize a retry.</summary>
public sealed record KiroDisplayError(string SessionId, string? ErrorType, string? Message, string? RetryErrorType);

/// <summary>Identity reported on an interaction mirror, not a JSON-RPC request ID or a permission.</summary>
public sealed record KiroInteraction(string SessionId, string? ToolCallId, string? AskId, string? AskKind,
    int? ConsentRound, string? RequesterSessionId, bool? Copy);

/// <summary>Display only. Options can have different shapes for tool consent and user questions.</summary>
public sealed record KiroPendingInteraction(KiroInteraction Interaction, string? InteractionType, string? Question,
    JsonElement? Options);

/// <summary>A reported decision, possibly made elsewhere. Never resolves a local permission callback.</summary>
public sealed record KiroInteractionResolved(KiroInteraction Interaction, string? Outcome, string? SelectedOption,
    string? Context);

public enum KiroSummarizationPhase { Started, Separator, Completed, Failed }

/// <summary>One summarization observation. A separator is not a success signal.</summary>
public sealed record KiroSummarization(string SessionId, KiroSummarizationPhase Phase,
    string? ConversationSummary = null, bool? Truncated = null, string? Reason = null);

/// <summary>Derived conversation context, not an assistant response chunk.</summary>
public sealed record KiroSummaryMessage(string SessionId, string? Content);
public sealed record KiroRecap(string SessionId, string? Text);
public sealed record KiroCheckpointRestoreAvailability(string SessionId, bool? Allowed, string? Reason);

/// <summary>The reporting session and the reported active session. Not a turn start or a steering entry.</summary>
public sealed record KiroSessionQueued(string SessionId, string ActiveSessionId);

/// <summary>Untrusted hook telemetry, not a hook request. Even a marked system message has no authority.</summary>
public sealed record KiroHookUpdate(string SessionId, JsonElement Hook)
{
    JsonElement Result => Hook.Field("output").Field("result");
    public string? AgentSubtaskId { get; init; }
    public string? HookId => Hook.Text("hookId");
    public string? OperationId => Hook.Text("operationId");
    public string? Name => Hook.Text("name");
    public string? Status => Hook.Text("status");
    public string? ActionType => Hook.Text("actionType");
    public int? ExitCode => Result.Field("exitCode") is { ValueKind: JsonValueKind.Number } code &&
        code.TryGetInt32(out var value) ? value : null;
    public bool? IsSystemMessage => Result.Flag("isSystemMessage");
    public string? ResultOutput => Result.Text("output");
}

/// <summary>Reported document references, not a request to open files or inject a message.</summary>
public sealed record KiroSteeringInclusion(string SessionId, IReadOnlyList<string> SteeringDocuments, string? AgentSubtaskId);

/// <summary>Index pass progress as reported to a session, not a count of that session's own records.</summary>
public sealed record KiroSessionIndexUpdate(string SessionId, string Phase, int? Indexed, int? Total);
