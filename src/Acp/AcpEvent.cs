using System.Text.Json;
using Acp.Protocol;

namespace Acp;

/// <summary>Connection-wide observations, in reader order. These do not replace RPC results.</summary>
public union AcpEvent(SessionOpened, SessionUpdateReceived, PromptReplied, ExtensionNotification,
    SessionClosed, ConnectionEnded, SessionsListed, SessionConfigurationSet, SessionDeleted, SessionForked);

public sealed record SessionOpened(string SessionId, SessionStart Initial)
{
    /// <summary>Effective snapshot, including any early configuration staged before the reply.</summary>
    public IReadOnlyList<SessionConfigOption> ConfigOptions { get; init; } = [];
    public SessionModes Modes { get; init; } = new(null, []);
}
public sealed record SessionsListed(ListSessionsResponse Page);
public sealed record SessionConfigurationSet(string SessionId, SetSessionConfigOptionResponse Response);
public sealed record SessionClosed(string SessionId);
/// <summary>Reported creation of a separate session, not a SessionOpened event.</summary>
public sealed record SessionForked(string SourceSessionId, ForkSessionResponse Response);
/// <summary>The agent acknowledged session/delete. Not evidence of physical erasure or remote inactivity.</summary>
public sealed record SessionDeleted(string SessionId, DeleteSessionResponse Response);
public sealed record PromptReplied(string SessionId, PromptResponse Response);
public sealed record ConnectionEnded(Exception? Error);

/// <summary>Timing relative to a request for this same session, not evidence of who caused the event.</summary>
public enum UpdateScope { OutsidePrompt, DuringPrompt, DuringLoad, DuringResume }

public sealed record SessionUpdateReceived(SessionNotification Notification, UpdateScope Scope);

/// <summary>A non-session/update notification, never a reverse request. Missing params are Undefined.</summary>
public sealed record ExtensionNotification(string Method, JsonElement Params);
