using Acp.Protocol;

namespace Acp;

/// <summary>Vendor-supplied identifiers, scoped to one session.</summary>
public sealed record AgentTurnIdentity(string TurnId, string? ExecutionId = null);

/// <summary>Opt-in adapter for agents with explicit turn boundaries outside client prompts.</summary>
/// <remarks>The normal prompt handler never receives these requests. Only a unique allow_once
/// option can be selected. The adapter must recognize its agent's live boundaries and reject replay.</remarks>
public interface IAgentTurnPermissions
{
    /// <summary>Return the current live turn ID for this session, or null to revoke the scope.
    /// Called on the reader for locally opened sessions outside client operations. Do not block or reenter.</summary>
    AgentTurnIdentity? TrackTurn(AgentTurnIdentity? current, SessionNotification update);

    /// <summary>Additional session IDs whose scopes must end, e.g. a vendor removal notification. Runs on the reader.</summary>
    IEnumerable<string> RevokedSessions(ExtensionNotification notification) => [];

    /// <summary>Runs off the reader with a matching live invocation. False or cancellation declines.</summary>
    ValueTask<bool> AllowOnceAsync(AgentTurnIdentity turn, PermissionContext context, CancellationToken cancellationToken);
}

// One permission scope, not a client prompt. The reader owns Tools. A new client operation
// can detach this scope under the connection lock and revoke it outside the lock.
internal sealed class AgentTurn(AgentTurnIdentity id) : IDisposable
{
    readonly CancellationTokenSource lifetime = new();
    public AgentTurnIdentity Id { get; } = id;
    public PendingTools Tools { get; } = new();
    public CancellationToken Cancellation => lifetime.Token;

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
