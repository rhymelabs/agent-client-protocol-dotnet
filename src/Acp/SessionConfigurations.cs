using Acp.Protocol;

namespace Acp;

// Only session/new needs to buffer unknown IDs. Load and resume name the session up front.
internal sealed record SessionSetup(string? SessionId = null, Action<SessionNotification>? OnReplay = null, bool Resuming = false)
{
    public Dictionary<string, SessionConfigOption[]> Early { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> EarlyModes { get; } = new(StringComparer.Ordinal);
    // Captured on the reader, before another operation can close and reopen the same ID.
    public SessionRegistration? Opened { get; set; }
}

// Loading or resuming an open ID shares its registration. After a close, create a new
// one: an old session handle must never operate on the reopened session.
internal sealed class SessionRegistration(string id)
{
    public string Id { get; } = id;
    public volatile bool Closed;
    public IReadOnlyList<SessionConfigOption> Options { get; set; } = [];
    public SessionModes Modes { get; set; } = new(null, []);
    public TaskCompletionSource? Changed { get; set; }

    public void SignalChange()
    {
        Changed?.TrySetResult();
        Changed = null;
    }

    public void EnsureOpen() => ObjectDisposedException.ThrowIf(Closed, typeof(AcpSession));
}

// Setup replies, set_config_option replies and config_option_update are snapshots,
// not patches. The connection reader is the only writer.
internal sealed class SessionConfigurations(CancellationToken disconnected)
{
    readonly Lock gate = new();
    readonly Dictionary<string, SessionRegistration> current = new(StringComparer.Ordinal);

    public bool IsOpen(string sessionId)
    {
        lock (gate) return current.ContainsKey(sessionId);
    }

    public IReadOnlyList<SessionConfigOption> Snapshot(SessionRegistration session)
    {
        lock (gate)
        {
            session.EnsureOpen();
            return session.Options;
        }
    }

    public SessionModes ModeSnapshot(SessionRegistration session)
    {
        lock (gate)
        {
            session.EnsureOpen();
            return session.Modes;
        }
    }

    public void Close(string sessionId)
    {
        lock (gate)
        {
            var session = current[sessionId];
            session.Closed = true;
            current.Remove(sessionId);
            session.SignalChange();
        }
    }

    public void Open(string sessionId, SessionConfigOption[]? inline, SessionModes modes, SessionSetup setup)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) throw new InvalidDataException("Empty ACP session ID.");
        var options = inline is { Length: > 0 } ? inline : setup.Early.GetValueOrDefault(sessionId) ?? [];
        lock (gate)
        {
            if (!current.TryGetValue(sessionId, out var session)) current.Add(sessionId, session = new(sessionId));
            else if (setup.SessionId == null)
                throw new InvalidDataException("Agent reused an active session ID for session/new.");
            setup.Opened = session;
            session.Modes = modes;
            Publish(session, options);
        }
    }

    public void UpdateMode(string sessionId, string modeId, SessionSetup? setup)
    {
        lock (gate)
        {
            if (setup?.SessionId == sessionId || !current.TryGetValue(sessionId, out var session))
            {
                if (setup != null && (setup.SessionId == null || setup.SessionId == sessionId))
                    setup.EarlyModes[sessionId] = modeId;
                return;
            }
            session.Modes = session.Modes with { CurrentModeId = modeId };
        }
    }

    public void Replace(string sessionId, SessionConfigOption[] options, SessionSetup? setup = null)
    {
        lock (gate)
        {
            // Stage snapshots until load or resume succeeds, even for an already open session.
            if (setup?.SessionId == sessionId || !current.TryGetValue(sessionId, out var session))
            {
                if (setup != null && (setup.SessionId == null || setup.SessionId == sessionId))
                    setup.Early[sessionId] = options;
                return;
            }
            Publish(session, options);
        }
    }

    static void Publish(SessionRegistration session, SessionConfigOption[] options)
    {
        session.Options = Array.AsReadOnly(options);
        session.SignalChange();
    }

    public async Task<IReadOnlyList<SessionConfigOption>> WaitAsync(SessionRegistration session,
        Func<IReadOnlyList<SessionConfigOption>, bool> matches, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, disconnected);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Capture the snapshot and its wake-up together. Never call host code under
            // the reader's lock or lose a replacement that arrives during evaluation.
            IReadOnlyList<SessionConfigOption> snapshot;
            Task next;
            lock (gate)
            {
                session.EnsureOpen();
                snapshot = session.Options;
                session.Changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                next = session.Changed.Task;
            }
            if (matches(snapshot)) return snapshot;
            try { await next.WaitAsync(lifetime.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && disconnected.IsCancellationRequested)
            {
                throw new IOException("ACP connection closed while waiting for session configuration.");
            }
        }
    }
}
