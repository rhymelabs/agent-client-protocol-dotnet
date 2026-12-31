using System.Text.Json;
using System.Text.Json.Nodes;
using static Acp.Kiro.KiroInteractionFields;

namespace Acp.Kiro;

/// <summary>Reply to a steering request. A queued message is not necessarily injected or consumed.</summary>
public sealed record KiroSteerResult(string SessionId, string MessageId, bool Queued, string? Dropped, JsonElement Result);

/// <summary>Reported session-wide clear. Does not undo a prior injection or cancel a prompt.</summary>
public sealed record KiroClearSteeringResult(string SessionId, bool Cleared, IReadOnlyList<string> MessageIds, JsonElement Result);

/// <summary>Explicit Kiro V3 controls for a pending client prompt. Not advertised through extensionMethods.</summary>
public static class KiroSteeringCommands
{
    /// <summary>Send one user instruction to the current prompt's session; never fall back to another prompt.</summary>
    public static async Task<KiroSteerResult> SteerKiroAsync(this AcpSession session, string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        // Kiro interprets these envelopes as notifications, not normal user instructions.
        var start = 0;
        while (start < message.Length && (char.IsWhiteSpace(message[start]) || message[start] == '\uFEFF')) start++;
        if (start == message.Length || message.AsSpan(start).StartsWith("[notification/", StringComparison.Ordinal))
            throw new ArgumentException("Expected user text, not a notification envelope.", nameof(message));

        var result = await SendAsync(session, "_session/steer", message, cancellationToken).ConfigureAwait(false);
        if (result.Flag("queued") is not bool queued || Identifier(result, "messageId") is not string id ||
            (result.Field("dropped").ValueKind != JsonValueKind.Undefined && (queued || Identifier(result, "dropped") == null)))
            throw new InvalidDataException("Invalid Kiro steering result.");
        return new(session.Id, id, queued, result.Text("dropped"), result);
    }

    /// <summary>Ask Kiro to clear outstanding steering for the session, not just the last message.</summary>
    public static async Task<KiroClearSteeringResult> ClearKiroSteeringAsync(this AcpSession session,
        CancellationToken cancellationToken = default)
    {
        var result = await SendAsync(session, "_session/steer/clear", null, cancellationToken).ConfigureAwait(false);
        if (result.Flag("cleared") is not bool cleared || Identifiers(result.Field("messageIds")) is not { } ids)
            throw new InvalidDataException("Invalid Kiro steering clear result.");
        return new(session.Id, cleared, ids, result);
    }

    static async Task<JsonElement> SendAsync(AcpSession session, string method, string? message, CancellationToken ct)
    {
        var args = new JsonObject { ["sessionId"] = session.Id };
        if (message != null) args["message"] = message;
        var result = await session.CallPromptExtensionAsync(method, JsonElement.Parse(args.ToJsonString()), ct)
            .ConfigureAwait(false);
        if (result.Field("sessionId").ValueKind != JsonValueKind.Undefined && result.Text("sessionId") != session.Id)
            throw new InvalidDataException("Kiro replied for a different steering session.");
        return result;
    }
}
