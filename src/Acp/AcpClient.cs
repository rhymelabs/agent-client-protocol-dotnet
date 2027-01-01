using System.Text.Json;
using Acp.Protocol;

namespace Acp;

public sealed record AcpClientOptions
{
    /// <summary>Maximum incoming UTF-8 bytes per JSON-RPC frame, excluding LF or CRLF. Default: 8 MiB.</summary>
    /// <remarks>Must be positive and at most Array.MaxLength - 2. Overflow fails the connection.</remarks>
    public int MaxIncomingFrameBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>Observe all sessions, including unsolicited updates, extension notifications and disconnect.</summary>
    /// <remarks>Runs synchronously on the reader. Do not block, throw or reenter the client.</remarks>
    public Action<AcpEvent>? OnEvent { get; init; }

    // Called on the reader, including during session setup. Do not block or reenter the client.
    public Action<SessionNotification>? OnSessionUpdate { get; init; }

    /// <summary>Optional, separate approval path for agent-initiated turns in open sessions. Default: decline.</summary>
    public IAgentTurnPermissions? AgentTurnPermissions { get; init; }

    /// <summary>For a pending client prompt, return an offered option ID, or null to cancel.</summary>
    /// <remarks>Decisions run serially per session. Other sessions and the reader may run concurrently.
    /// Honor cancellation, keep cancellation callbacks short, and don't reenter the client.</remarks>
    public Func<PermissionContext, CancellationToken, ValueTask<string?>>? RequestPermissionAsync { get; init; }
}

public sealed class AcpException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
    /// <summary>Optional agent-supplied JSON-RPC error data. Undefined if omitted.</summary>
    public JsonElement ErrorData { get; init; }
}

/// <summary>One ACP v1 connection. The caller owns both streams and the agent process.</summary>
public sealed class AcpClient : IAsyncDisposable
{
    readonly Connection connection;
    public InitializeResponse Agent { get; }

    AcpClient(Connection connection, InitializeResponse agent) => (this.connection, Agent) = (connection, agent);

    public static async Task<AcpClient> ConnectAsync(Stream input, Stream output,
        AcpClientOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = new Connection(input, output, options ?? new());
        try
        {
            var request = new InitializeRequest
            {
                ProtocolVersion = AcpMethods.Version,
                ClientCapabilities = new() { Session = new() { ConfigOptions = new() { Boolean = new() } } }
            };
            var agent = await connection.CallAsync(AcpMethods.Initialize, request, AcpJson.Default.InitializeRequest,
                AcpJson.Default.InitializeResponse, cancellationToken).ConfigureAwait(false);
            if (agent.ProtocolVersion != AcpMethods.Version)
                throw new NotSupportedException($"Expected ACP v1, received v{agent.ProtocolVersion}.");
            return new AcpClient(connection, agent);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Call a vendor extension, not a standard ACP method. Check its advertised capability first.</summary>
    /// <remarks>Correlated by RPC ID only. No retries or implicit session lifecycle changes.</remarks>
    public Task<JsonElement> CallExtensionAsync(string method, JsonElement parameters,
        CancellationToken cancellationToken = default)
    {
        ValidateExtension(method, parameters);
        return connection.CallAsync(method, parameters, AcpJson.Default.JsonElement, AcpJson.Default.JsonElement, cancellationToken);
    }

    internal static void ValidateExtension(string method, JsonElement parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (method.Length < 2 || method[0] != '_') throw new ArgumentException("Expected an ACP extension method.", nameof(method));
        if (parameters.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected an object.", nameof(parameters));
    }

    bool Advertised(string method) => Agent.AgentCapabilities?.SessionCapabilities is
        { ValueKind: JsonValueKind.Object } capabilities &&
        capabilities.TryGetProperty(method, out var value) && value.ValueKind == JsonValueKind.Object;

    /// <summary>Read one page of saved sessions. Pass NextCursor verbatim for the next page. Does not load them.</summary>
    public Task<ListSessionsResponse> ListSessionsAsync(string? workingDirectory = null, string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        if (workingDirectory != null && !Path.IsPathFullyQualified(workingDirectory))
            throw new ArgumentException("ACP requires an absolute path.", nameof(workingDirectory));
        if (!Advertised("list")) throw new NotSupportedException("The agent did not advertise session/list.");
        var request = new ListSessionsRequest { Cwd = workingDirectory, Cursor = cursor };
        return connection.CallAsync(AcpMethods.SessionList, request, AcpJson.Default.ListSessionsRequest,
            AcpJson.Default.ListSessionsResponse, cancellationToken);
    }

    /// <summary>Ask the agent to delete a saved session from its list. Never implicitly closes an open session.</summary>
    /// <remarks>Requires sessionCapabilities.delete and an ID not open or busy on this connection.
    /// If interrupted after dispatch, the outcome may be unknown. No automatic retry.</remarks>
    public Task<DeleteSessionResponse> DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!Advertised("delete")) throw new NotSupportedException("The agent did not advertise session/delete.");
        var request = new DeleteSessionRequest { SessionId = sessionId };
        return connection.CallAsync(AcpMethods.SessionDelete, request, AcpJson.Default.DeleteSessionRequest,
            AcpJson.Default.DeleteSessionResponse, cancellationToken);
    }

    AcpSession Opened(SessionSetup setup, SessionStart initial) =>
        new(connection, setup.Opened!, initial, Advertised("close"), Advertised("fork"));

    public Task<AcpSession> CreateSessionAsync(string workingDirectory, CancellationToken cancellationToken = default) =>
        CreateSessionAsync(new NewSessionRequest { Cwd = workingDirectory, McpServers = [] }, cancellationToken);

    public async Task<AcpSession> CreateSessionAsync(NewSessionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Path.IsPathFullyQualified(request.Cwd))
            throw new ArgumentException("ACP requires an absolute path.", nameof(request));
        var setup = new SessionSetup();
        var response = await connection.CallAsync(AcpMethods.SessionNew, request, AcpJson.Default.NewSessionRequest,
            AcpJson.Default.NewSessionResponse, cancellationToken, setup: setup).ConfigureAwait(false);
        return Opened(setup, response);
    }

    /// <summary>Load an existing session using the original absolute workspace path. Never creates a replacement.</summary>
    public Task<AcpSession> LoadSessionAsync(string sessionId, string workingDirectory,
        CancellationToken cancellationToken = default) => LoadSessionAsync(sessionId, workingDirectory, null, cancellationToken);

    /// <summary>Observe matching session updates on the reader during load, before the reply.</summary>
    /// <remarks>Updates also reach OnSessionUpdate. A failed load may have already replayed partial history.</remarks>
    public Task<AcpSession> LoadSessionAsync(string sessionId, string workingDirectory,
        Action<SessionNotification>? onReplay, CancellationToken cancellationToken = default) =>
        LoadSessionAsync(new LoadSessionRequest { SessionId = sessionId, Cwd = workingDirectory, McpServers = [] },
            onReplay, cancellationToken);

    public async Task<AcpSession> LoadSessionAsync(LoadSessionRequest request,
        Action<SessionNotification>? onReplay = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        if (!Path.IsPathFullyQualified(request.Cwd))
            throw new ArgumentException("ACP requires an absolute path.", nameof(request));
        if (Agent.AgentCapabilities?.LoadSession != true)
            throw new NotSupportedException("The agent did not advertise session/load.");
        var setup = new SessionSetup(request.SessionId, onReplay);
        var response = await connection.CallAsync(AcpMethods.SessionLoad, request, AcpJson.Default.LoadSessionRequest,
            AcpJson.Default.LoadSessionResponse, cancellationToken, setup: setup).ConfigureAwait(false);
        return Opened(setup, response);
    }

    /// <summary>Resume a saved session without requesting history. Never falls back to load or new.</summary>
    public async Task<AcpSession> ResumeSessionAsync(string sessionId, string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!Path.IsPathFullyQualified(workingDirectory))
            throw new ArgumentException("ACP requires an absolute path.", nameof(workingDirectory));
        if (!Advertised("resume")) throw new NotSupportedException("The agent did not advertise session/resume.");
        var request = new ResumeSessionRequest { SessionId = sessionId, Cwd = workingDirectory };
        var setup = new SessionSetup(sessionId, Resuming: true);
        var response = await connection.CallAsync(AcpMethods.SessionResume, request, AcpJson.Default.ResumeSessionRequest,
            AcpJson.Default.ResumeSessionResponse, cancellationToken, setup: setup).ConfigureAwait(false);
        return Opened(setup, response);
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
