using System.Text.Json;
using Acp.Protocol;
using static Acp.Kiro.KiroInteractionFields;

namespace Acp.Kiro;

/// <summary>Attach one monitor per connection via AcpClientOptions.OnEvent. Never sends an RPC.</summary>
/// <remarks>Observe and the report callback run serially on the reader. No completed transcript is stored.</remarks>
public sealed class KiroSessionMonitor(Action<KiroActivity> report)
{
    readonly Action<KiroActivity> emit = report ?? throw new ArgumentNullException(nameof(report));
    readonly Dictionary<(string Session, string Turn), KiroTurn> active = [];
    readonly KiroConductor conductor = new(report);
    readonly KiroPeerMessages peers = new(report);
    readonly KiroSteering steering = new();

    public KiroConductorState GetConductorState(string sessionId) => conductor.Get(sessionId);

    public void Observe(AcpEvent item)
    {
        switch (item)
        {
            case SessionOpened opened:
                conductor.Catalog(opened.SessionId, opened.ConfigOptions);
                conductor.Activation(opened.SessionId, KiroMetadata.From(opened.Initial.Value as AcpObject));
                emit(opened);
                break;
            case SessionConfigurationSet configured:
                conductor.Catalog(configured.SessionId, configured.Response.ConfigOptions);
                break;
            case SessionsListed listed:
                foreach (var row in listed.Page.Sessions)
                    if (row != null && !string.IsNullOrWhiteSpace(row.SessionId))
                        conductor.Activation(row.SessionId, KiroMetadata.From(row));
                break;
            case SessionUpdateReceived update when update.Scope != UpdateScope.DuringLoad:
                ObserveUpdate(update.Notification, update.Scope);
                break;
            case ExtensionNotification extension: ObserveExtension(extension.Method, extension.Params); break;
            case PromptReplied reply: emit(reply); break;
            case SessionForked forked: emit(forked); break;
            case SessionClosed closed:
                LoseTurns(closed.SessionId);
                conductor.Forget(closed.SessionId);
                emit(closed);
                break;
            case SessionDeleted deleted:
                LoseTurns(deleted.SessionId);
                conductor.Forget(deleted.SessionId);
                emit(deleted);
                break;
            case ConnectionEnded ended:
                LoseTurns(null);
                conductor.Clear();
                emit(ended);
                break;
        }
    }

    void ObserveUpdate(SessionNotification notification, UpdateScope scope)
    {
        var session = notification.SessionId;
        var info = KiroMetadata.From(notification.Update.Value as AcpObject);
        if (string.IsNullOrWhiteSpace(session) || info.Flag("replay") == true) return;
        // A resume can fail after an early catalog. SessionOpened publishes the effective snapshot on success.
        if (scope != UpdateScope.DuringResume && notification.Update is ConfigOptionUpdate config)
            conductor.Catalog(session, config.ConfigOptions);
        if (notification.Update is ToolCall or ToolCallUpdateNotification) peers.ObserveTool(session, notification.Update, info);
        if (notification.Update is UserMessageChunk && KiroPeerMessage.FromTranscript(notification) is { } peer)
            peers.Receive(peer);
        if (info.ValueKind != JsonValueKind.Object) return;

        // Kiro sets the wake flag on message/thought chunks and sometimes tool calls,
        // not necessarily on turn_start. replayId is also present on *live* chunks.
        if (notification.Update is AgentMessageChunk or AgentThoughtChunk or ToolCall or ToolCallUpdateNotification)
        {
            if (info.Field("agentInitiated").ValueKind == JsonValueKind.True)
                ObserveTurn(session, info, scope, KiroTurnPhase.AgentInitiationReported);
        }
        else if (notification.Update is SessionInfoUpdate) ObserveInfo(notification, scope, info);
    }

    void ObserveInfo(SessionNotification notification, UpdateScope scope, JsonElement info)
    {
        var session = notification.SessionId;
        switch (info.Text("kind"))
        {
            case "turn_start": ObserveTurn(session, info, scope, KiroTurnPhase.Started); break;
            case "turn_completion": ObserveTurn(session, info, scope, KiroTurnPhase.CompletionReported); break;
            case "turn_end": ObserveTurn(session, info, scope, KiroTurnPhase.Ended); break;
            case "session_usage": emit(KiroUsage.Session(session, info)); break;
            case "context_usage": emit(KiroUsage.Context(session, info)); break;
            case "user_message_id_assigned" when Identifier(info, "userMessageId") is string id:
                emit(new KiroUserMessageIdAssigned(session, id, scope));
                break;
            case "display_error":
                emit(new KiroDisplayError(session, info.Text("errorType"), info.Text("message"), info.Text("retryErrorType")));
                break;
            case "pending_interaction":
                emit(new KiroPendingInteraction(Interaction(session, info), info.Text("interactionType"), info.Text("question"),
                    info.Field("options") is { ValueKind: JsonValueKind.Array } options ? options : null));
                break;
            case "interaction_resolved":
                emit(new KiroInteractionResolved(Interaction(session, info), info.Text("outcome"), info.Text("selectedOption"),
                    info.Text("context")));
                break;
            case "summarization_started": emit(new KiroSummarization(session, KiroSummarizationPhase.Started)); break;
            case "summarization_separator": emit(new KiroSummarization(session, KiroSummarizationPhase.Separator)); break;
            case "summarization_completed":
                emit(new KiroSummarization(session, KiroSummarizationPhase.Completed,
                    info.Text("conversationSummary"), info.Flag("truncated")));
                break;
            case "summarization_failed":
                emit(new KiroSummarization(session, KiroSummarizationPhase.Failed, Reason: info.Text("reason")));
                break;
            case "summary_message": emit(new KiroSummaryMessage(session, info.Text("content"))); break;
            case "recap": emit(new KiroRecap(session, info.Text("text"))); break;
            case "checkpoint_restore_availability":
                var availability = info.Field("availability");
                emit(new KiroCheckpointRestoreAvailability(session, availability.Flag("allowed"), availability.Text("reason")));
                break;
            case "queued" when Identifier(info, "activeSessionId") is string activeSession:
                emit(new KiroSessionQueued(session, activeSession));
                break;
            case "hook_update" when info.Field("hook") is { ValueKind: JsonValueKind.Object } hook:
                emit(new KiroHookUpdate(session, hook) { AgentSubtaskId = Identifier(info, "agentSubtaskId") });
                break;
            case "session_index_update" when Identifier(info, "phase") is string phase:
                emit(new KiroSessionIndexUpdate(session, phase, Count(info.Field("indexed")), Count(info.Field("total"))));
                break;
            case "network_configuration" when info.Field("networkConfiguration") is { ValueKind: JsonValueKind.Object } network:
                emit(new KiroNetworkConfiguration(session, network));
                break;
            case "repositories_update" when KiroRepositoriesUpdate.Parse(session, info.Field("repositories")) is { } repositories:
                emit(repositories);
                break;
            case "suggested_prompts" when Identifiers(info.Field("prompts")) is { } prompts:
                emit(new KiroSuggestedPrompts(session, prompts));
                break;
            case "turn_timing" when KiroTurnTiming.Parse(session, info) is { } timing:
                emit(timing);
                break;
            case "steering_inclusion" when Identifiers(info.Field("steeringDocuments")) is { } documents:
                emit(new KiroSteeringInclusion(session, documents, Identifier(info, "agentSubtaskId")));
                break;
            case "steering_queued" when Identifier(info, "messageId") is string queued:
                steering.Queued(session, queued);
                emit(new KiroSteeringQueued(session, queued, info.Text("content")));
                break;
            case "steering_cleared" when Identifiers(info.Field("messageIds")) is { } cleared:
                emit(steering.Cleared(session, cleared));
                break;
            case "steering_injected":
                var notice = info.Field("notification");
                var messageId = Identifier(info, "messageId");
                var injected = new KiroSteeringInjected(session, messageId, notice.Text("notifyId"),
                    notice.Text("sender"), notice.Text("callerSessionId"))
                {
                    Content = info.Text("content"),
                    NotificationSeverity = info.Text("notificationSeverity"),
                    NotificationKind = notice.Text("kind"),
                    NotificationStatus = notice.Text("status"),
                    BufferOnly = notice.Flag("bufferOnly"),
                    MatchedQueue = steering.Injected(session, messageId)
                };
                emit(injected);
                if (injected.Sender == "peer")
                    peers.Receive(new(session, injected.CallerSessionId, injected.NotifyId,
                        injected.NotificationStatus ?? injected.NotificationSeverity, injected.Content, KiroPeerMessageSource.Steering));
                break;
            case "focus_update":
                var activity = info.Field("activity");
                emit(new KiroSessionFocus(session, info.Text("status"), Boolean(activity.Field("turnActive")),
                    Count(activity.Field("runningWorkflows")), Count(activity.Field("pausedWorkflows"))));
                break;
            default:
                if (notification.GetKiroModelEvent() is { } model) emit(model);
                break;
        }
    }

    static KiroInteraction Interaction(string session, JsonElement info)
    {
        // The mirror has its own nested ask metadata. Never correlate using the tool ID alone.
        var ask = info.Field("_meta").Field("kiro");
        return new(session, Identifier(info, "toolCallId"), Identifier(ask, "askId"), ask.Text("askKind"),
            Count(info.Field("consentRound")), Identifier(ask.Field("requester"), "sessionId"), info.Flag("copy"));
    }

    void ObserveTurn(string session, JsonElement info, UpdateScope scope, KiroTurnPhase phase)
    {
        string? id = Identifier(info, "turnId");
        string? execution = Identifier(info, "executionId");
        var prior = id == null ? null : active.GetValueOrDefault((session, id));
        // Never apply an ambiguous terminal or wake to the most recent turn by position.
        bool conflict = prior?.ExecutionId != null && execution != null && prior.ExecutionId != execution;
        if (conflict) prior = null;
        var initiated = Boolean(info.Field("agentInitiated"));
        var reason = initiated == true ? info.Text("agentInitiatedReason") : null;
        var turn = prior ?? new KiroTurn(session, id, execution, phase);
        var updated = turn with
        {
            Phase = phase,
            ExecutionId = turn.ExecutionId ?? execution,
            AgentInitiated = turn.AgentInitiated == true ? true : initiated ?? turn.AgentInitiated,
            AgentInitiatedReason = turn.AgentInitiatedReason ?? reason
        };
        switch (phase)
        {
            case KiroTurnPhase.Started:
                if (prior != null) return;
                updated = updated with { StartScope = scope, StartedAt = Timestamp(info) };
                if (id != null && !conflict) active.Add((session, id), updated);
                break;
            case KiroTurnPhase.AgentInitiationReported:
                // Successive chunks may repeat the same evidence. Emit the first and any new reason only.
                if (prior is { AgentInitiated: true } && prior.AgentInitiatedReason == updated.AgentInitiatedReason) return;
                if (prior != null) active[(session, id!)] = updated;
                break;
            case KiroTurnPhase.CompletionReported:
                updated = updated with { Completion = KiroUsage.Completion(info) };
                if (prior != null) active[(session, id!)] = updated;
                break;
            case KiroTurnPhase.Ended:
                updated = updated with
                {
                    EndedAt = Timestamp(info),
                    StopReason = info.Text("stopReason") ?? info.Field("turnEnd").Text("stopReason")
                };
                if (prior != null) active.Remove((session, id!));
                if (!conflict && !active.Keys.Any(key => key.Session == session)) peers.Lose(session);
                break;
        }
        emit(updated);
    }

    void LoseTurns(string? session)
    {
        peers.Lose(session);
        steering.Forget(session);
        foreach (var (key, turn) in active)
        {
            if (session != null && key.Session != session) continue;
            active.Remove(key);
            emit(turn with { Phase = KiroTurnPhase.ObservationLost });
        }
    }

    void ObserveExtension(string method, JsonElement data)
    {
        if (method == "_kiro/memory/syncStatus" && Identifier(data, "state") is string state)
            emit(new KiroMemorySyncStatus(state));
        else if (method == "_kiro/progressive_context/items_changed" && Identifier(data, "sessionId") is string session)
            conductor.Resources(session, data);
        else if (method == "_kiro/sessions/changed")
        {
            if (data.Field("upserted") is { ValueKind: JsonValueKind.Array } rows)
                foreach (var row in rows.EnumerateArray())
                    if (Identifier(row, "sessionId") is string id)
                    {
                        conductor.Activation(id, row);
                        emit(new KiroSessionPatch(id, row));
                    }
            foreach (var id in KiroRoster.RemovedIds(data))
            {
                LoseTurns(id);
                conductor.Forget(id);
                emit(new KiroSessionRemoved(id));
            }
        }
        else if (method == "_kiro/session/notify" && Identifier(data, "sessionId") is string recipient &&
            data.Text("sender") is string sender && data.Text("message") is string message)
        {
            var note = new KiroSessionNotice(recipient, data.Text("callerSessionId"), sender, data.Text("severity"),
                message, data.Text("notifyId"), data.Text("workflowId"), data.Text("nodeId"), Count(data.Field("deliveryCount")));
            emit(note);
            if (sender == "peer") peers.Receive(new(recipient, note.CallerSessionId, note.NotifyId, note.Severity,
                message, KiroPeerMessageSource.Notice));
        }
        else if (method.StartsWith("_kiro/workflow/", StringComparison.Ordinal) &&
            Identifier(data, "parentSessionId") is string parent && Identifier(data, "workflowId") is string workflow)
        {
            emit(new KiroWorkflowEvent(parent, workflow, method, data.Text("nodeId"), data.Text("status")));
        }
    }

    static DateTimeOffset? Timestamp(JsonElement info) => info.Field("timestamp") is { ValueKind: JsonValueKind.String } value
        && value.TryGetDateTimeOffset(out var time) ? time : null;

    static bool? Boolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False
        ? value.GetBoolean() : null;
}
