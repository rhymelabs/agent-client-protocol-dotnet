using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Acp.Protocol;

namespace Acp;

/// <summary>The original setup reply. Only session/new returns the session ID on the wire.</summary>
public union SessionStart(NewSessionResponse, LoadSessionResponse, ResumeSessionResponse);

/// <summary>Zero or more notifications, then exactly one prompt response on success.</summary>
public union PromptEvent(SessionNotification, PromptResponse);

public sealed class AcpSession
{
    readonly Connection connection;
    readonly SessionRegistration registration;
    readonly bool canClose;
    public SessionStart Initial { get; }
    public string Id => registration.Id;
    public bool IsClosed => registration.Closed;

    internal AcpSession(Connection connection, SessionRegistration registration, SessionStart initial, bool canClose) =>
        (this.connection, this.registration, Initial, this.canClose) = (connection, registration, initial, canClose);

    /// <summary>Explicitly close this session, not the connection. This can interrupt agent-initiated work.</summary>
    public Task<CloseSessionResponse> CloseAsync(CancellationToken cancellationToken = default)
    {
        if (!canClose) throw new NotSupportedException("The agent did not advertise session/close.");
        var request = new CloseSessionRequest { SessionId = Id };
        return connection.CallAsync(AcpMethods.SessionClose, request, AcpJson.Default.CloseSessionRequest,
            AcpJson.Default.CloseSessionResponse, cancellationToken, session: registration);
    }

    /// <summary>Latest complete configuration snapshot in wire order. May be empty before discovery.</summary>
    public IReadOnlyList<SessionConfigOption> ConfigOptions => connection.Configurations.Snapshot(registration);

    /// <summary>Wait for a snapshot containing the named select or boolean. Supply a deadline for optional settings.</summary>
    public Task<IReadOnlyList<SessionConfigOption>> WaitForConfigOptionAsync(string optionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(optionId);
        return WaitForConfigOptionsAsync(options => options.Any(option => option switch
        {
            SessionConfigSelect select => select.Id == optionId,
            SessionConfigBoolean toggle => toggle.Id == optionId,
            _ => false
        }), cancellationToken);
    }

    /// <summary>Wait until the current session snapshot matches. No request is sent.</summary>
    /// <remarks>Use a pure predicate and a deadline. Intermediate snapshots may be skipped.</remarks>
    public Task<IReadOnlyList<SessionConfigOption>> WaitForConfigOptionsAsync(
        Func<IReadOnlyList<SessionConfigOption>, bool> matches, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(matches);
        return connection.Configurations.WaitAsync(registration, matches, cancellationToken);
    }

    /// <summary>Returns the agent's full replacement catalog, not the requested value.</summary>
    public Task<SetSessionConfigOptionResponse> SetConfigOptionAsync(string configId, ConfigValue value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configId);
        if (value.Value == null) throw new ArgumentException("A select or boolean value is required.", nameof(value));
        var request = new SetSessionConfigOptionRequest { SessionId = Id, ConfigId = configId, Value = value };
        return connection.CallAsync(AcpMethods.SessionSetConfigOption, request, AcpJson.Default.SetSessionConfigOptionRequest,
            AcpJson.Default.SetSessionConfigOptionResponse, cancellationToken, session: registration);
    }

    public async IAsyncEnumerable<PromptEvent> PromptAsync(string text,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var turn = new Turn(Id, lifetime.Token);
        var request = new PromptRequest { SessionId = Id, Prompt = [new TextContent { Text = text }] };
        var response = connection.CallAsync(AcpMethods.SessionPrompt, request, AcpJson.Default.PromptRequest,
            AcpJson.Default.PromptResponse, lifetime.Token, turn, session: registration);
        bool drained = false;
        try
        {
            await foreach (var notification in turn.Updates.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (!lifetime.IsCancellationRequested) yield return notification;
            }
            drained = true;
        }
        finally
        {
            // Breaking out of the stream must not leave a prompt running unnoticed.
            if (!drained)
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                try { await response.ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            }
        }
        yield return await response.ConfigureAwait(false);
    }
}

internal sealed record Turn(string SessionId, CancellationToken Cancellation)
{
    public PendingTools Tools { get; } = new();

    // Fail visibly instead of dropping updates or blocking the RPC reader behind a paused UI.
    public Channel<SessionNotification> Updates { get; } = Channel.CreateBounded<SessionNotification>(256);
}
