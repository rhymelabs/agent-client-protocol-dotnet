using System.Text.Json;
using Acp.Protocol;

namespace Acp.Kiro;

public enum KiroPeerMessageSource { Notice, Steering, Transcript }

/// <summary>Recipient-side evidence. A missing notification ID prevents deduplication.</summary>
public sealed record KiroPeerMessage(string SessionId, string? CallerSessionId, string? NotifyId,
    string? Severity, string? Message, KiroPeerMessageSource Source)
{
    /// <summary>Project an individual peer transcript chunk, including during load. Never a new delivery by itself.</summary>
    public static KiroPeerMessage? FromTranscript(SessionNotification notification)
    {
        if (notification.Update is not UserMessageChunk { Content: TextContent text } chunk) return null;
        var note = KiroMetadata.From(chunk).Field("notification");
        return note.Text("sender") == "peer" ? new(notification.SessionId, note.Text("callerSessionId"),
            note.Text("notifyId"), note.Text("status"), text.Text, KiroPeerMessageSource.Transcript) : null;
    }
}

public enum KiroPeerSendPhase { Attempted, ToolCompleted, ToolFailed, ToolCancelled, ObservationLost }

/// <summary>Sender-side tool observation per target. A completed tool is not a recipient receipt.</summary>
public sealed record KiroPeerSend(string SessionId, string ToolCallId, string RecipientSessionId,
    string Message, string? Severity, KiroPeerSendPhase Phase)
{
    public string? ResultSessionId { get; init; }
    public string? RecipientOutcome { get; init; }
}

internal sealed class KiroPeerMessages(Action<KiroActivity> emit)
{
    // Do not retain a transcript. Only keep live sends and a bounded window of recent recipient keys.
    const int Window = 1024;
    readonly HashSet<(string Recipient, string Id)> seen = [];
    readonly Queue<(string Recipient, string Id)> order = [];
    readonly Dictionary<(string Session, string Tool), KiroPeerSend[]> pending = [];

    public void Receive(KiroPeerMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.NotifyId))
        {
            var key = (message.SessionId, message.NotifyId);
            if (!seen.Add(key)) return;
            order.Enqueue(key);
            if (order.Count > Window) seen.Remove(order.Dequeue());
        }
        emit(message);
    }

    public void ObserveTool(string session, SessionUpdate update, JsonElement meta)
    {
        switch (update)
        {
            case ToolCall call:
                Observe(session, call.ToolCallId, call.Title, call.Name, call.Status, call.RawInput, call.RawOutput, meta, true);
                break;
            case ToolCallUpdateNotification change:
                Observe(session, change.ToolCallId, change.Title, change.Name, change.Status, change.RawInput, change.RawOutput, meta, false);
                break;
        }
    }

    void Observe(string session, string id, string? title, string? name, string? status,
        JsonElement? rawInput, JsonElement? rawOutput, JsonElement meta, bool start)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var key = (session, id);
        var previous = pending.GetValueOrDefault(key);
        var tool = meta.Text("toolId") ?? name;
        // 3.14 sends title + structured input but often omits name. A title alone never identifies a send.
        bool candidate = tool == "send_message" || (tool == null && (title == "Send Message" || (!start && previous != null)));
        var sends = !candidate ? null : rawInput is { } input ? Parse(session, id, input) : start ? null : previous;
        if (previous != null && (start || sends == null || !previous.SequenceEqual(sends)))
        {
            pending.Remove(key);
            foreach (var send in previous) emit(send with { Phase = KiroPeerSendPhase.ObservationLost });
            previous = null;
        }
        if (sends == null) return;
        var phase = status switch
        {
            "completed" => KiroPeerSendPhase.ToolCompleted,
            "failed" => KiroPeerSendPhase.ToolFailed,
            "cancelled" => KiroPeerSendPhase.ToolCancelled,
            _ => KiroPeerSendPhase.Attempted
        };
        if (previous == null)
        {
            // A repeated or unmatched terminal patch must not manufacture a second attempt.
            if (!start && phase != KiroPeerSendPhase.Attempted) return;
            pending[key] = sends;
            foreach (var send in sends) emit(send);
        }
        if (phase == KiroPeerSendPhase.Attempted) return;
        pending.Remove(key);
        var output = rawOutput ?? default;
        var recipients = output.Field("recipients");
        if (recipients.ValueKind == JsonValueKind.Undefined) recipients = meta.Field("sendMessage").Field("recipients");
        foreach (var send in sends)
            emit(send with { Phase = phase, ResultSessionId = output.Text("sessionId"),
                RecipientOutcome = Outcome(recipients, send.RecipientSessionId) });
    }

    static string? Outcome(JsonElement rows, string recipient)
    {
        if (rows.ValueKind != JsonValueKind.Array) return null;
        string? outcome = null;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.Text("sessionId") != recipient) continue;
            if (outcome != null || row.Text("outcome") is not { Length: > 0 } value) return null;
            outcome = value;
        }
        return outcome;
    }

    static KiroPeerSend[]? Parse(string sender, string id, JsonElement input)
    {
        if (input.Text("message") is not { } body) return null;
        var single = input.Field("sessionId");
        var many = input.Field("sessionIds");
        var recipients = new List<string>();
        if (single.ValueKind == JsonValueKind.String && many.ValueKind == JsonValueKind.Undefined &&
            !string.IsNullOrWhiteSpace(single.GetString())) recipients.Add(single.GetString()!);
        else if (single.ValueKind == JsonValueKind.Undefined && many.ValueKind == JsonValueKind.Array &&
            many.GetArrayLength() is >= 1 and <= 16)
        {
            foreach (var item in many.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()) ||
                    recipients.Contains(item.GetString()!)) return null;
                recipients.Add(item.GetString()!);
            }
        }
        else return null;
        return recipients.Select(target => new KiroPeerSend(sender, id, target, body,
            input.Text("severity"), KiroPeerSendPhase.Attempted)).ToArray();
    }

    public void Lose(string? session)
    {
        foreach (var (key, sends) in pending)
        {
            if (session != null && key.Session != session) continue;
            pending.Remove(key);
            foreach (var send in sends) emit(send with { Phase = KiroPeerSendPhase.ObservationLost });
        }
    }
}
