using System.Text.Json;

namespace Acp.Kiro;

/// <summary>Session lifecycle and selected Kiro observations. The original traffic remains available via AcpEvent.</summary>
public union KiroActivity(SessionOpened, SessionClosed, PromptReplied, ConnectionEnded, KiroTurn,
    KiroSessionUsage, KiroContextUsage, KiroSessionFocus, KiroSessionPatch, KiroSessionRemoved,
    KiroSessionNotice, KiroSteeringInjected, KiroWorkflowEvent, KiroModelEvent, KiroConductorState,
    KiroPeerMessage, KiroPeerSend, KiroMemorySyncStatus, KiroUserMessageIdAssigned, KiroDisplayError,
    KiroPendingInteraction, KiroInteractionResolved, KiroSummarization, KiroSummaryMessage, KiroRecap,
    KiroCheckpointRestoreAvailability, KiroSteeringQueued, KiroSteeringCleared, SessionDeleted,
    SessionForked, KiroSessionQueued, KiroHookUpdate, KiroSteeringInclusion, KiroSessionIndexUpdate,
    KiroNetworkConfiguration, KiroRepositoriesUpdate, KiroSuggestedPrompts, KiroTurnTiming);

public enum KiroTurnPhase { Started, AgentInitiationReported, CompletionReported, Ended, ObservationLost }

/// <summary>Immutable snapshot, not a delta. StartScope is null if no matching start was observed.</summary>
/// <remarks>OutsidePrompt describes timing. Only AgentInitiated == true reports an explicit Kiro attribution.</remarks>
public sealed record KiroTurn(string SessionId, string? TurnId, string? ExecutionId, KiroTurnPhase Phase)
{
    public UpdateScope? StartScope { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public bool? AgentInitiated { get; init; }
    public string? AgentInitiatedReason { get; init; }
    public KiroTurnCompletion? Completion { get; init; }
    public string? StopReason { get; init; }
}

/// <summary>Partial activity report. An idle status is not a turn boundary.</summary>
public sealed record KiroSessionFocus(string SessionId, string? Status, bool? TurnActive,
    int? RunningWorkflows, int? PausedWorkflows);

/// <summary>One upsert, not a replacement. Check Fields for presence before clearing a value.</summary>
public sealed record KiroSessionPatch(string SessionId, JsonElement Fields)
{
    public string? Status => Fields.Text("status");
    public string? Title => Fields.Text("title");
    public string? Description => Fields.Text("description");
    public bool? ConductorActivated => Fields.Flag("conductorActivated");
    public KiroSessionTools ReportedTools => KiroSessionTools.FromSettings(Fields.Field("sessionTools"));
    public KiroSessionRelationships? Relationships => KiroReporting.Relationships(Fields);
}

public sealed record KiroSessionRemoved(string SessionId);

/// <summary>Delivery notice, not an instruction, permission, or proof of a turn.</summary>
public sealed record KiroSessionNotice(string SessionId, string? CallerSessionId, string Sender,
    string? Severity, string Message, string? NotifyId, string? WorkflowId, string? NodeId, int? DeliveryCount);

/// <summary>Reported queue entry. Content is untrusted and has not necessarily been injected.</summary>
public sealed record KiroSteeringQueued(string SessionId, string MessageId, string? Content);

/// <summary>Steering into an existing turn. A matching notice is not a second delivery.</summary>
public sealed record KiroSteeringInjected(string SessionId, string? MessageId, string? NotifyId,
    string? Sender, string? CallerSessionId)
{
    /// <summary>Injection text as reported, not a copy of the queue entry or the notice body.</summary>
    public string? Content { get; init; }
    public string? NotificationSeverity { get; init; }
    public string? NotificationKind { get; init; }
    public string? NotificationStatus { get; init; }
    public bool? BufferOnly { get; init; }
    /// <summary>True only on a transition from an observed queue entry for this session and message ID.</summary>
    public bool MatchedQueue { get; init; }
}

/// <summary>Explicitly removed IDs. Clearing can follow injection and does not imply cancellation.</summary>
public sealed record KiroSteeringCleared(string SessionId, IReadOnlyList<string> MessageIds)
{
    /// <summary>IDs last seen queued, without an observed injection.</summary>
    public IReadOnlyList<string> MatchedQueuedMessageIds { get; init; } = [];
    /// <summary>IDs last seen injected, including notifications that had no observed queue entry.</summary>
    public IReadOnlyList<string> MatchedInjectedMessageIds { get; init; } = [];
}

/// <summary>Workflow progress names the parent, not necessarily an executing session.</summary>
public sealed record KiroWorkflowEvent(string ParentSessionId, string WorkflowId, string Method,
    string? NodeId, string? Status);
