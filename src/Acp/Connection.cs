using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Acp.Protocol;

namespace Acp;

// The reader orders observations and terminal replies. Host decisions run off the
// reader, serially within a session but independently across sessions.
internal sealed class Connection : IAsyncDisposable
{
    sealed class Pending(long id, Turn? turn, Action<JsonElement> decode, SessionSetup? setup)
    {
        public long Id { get; } = id;
        public Turn? Turn { get; } = turn;
        public SessionSetup? Setup { get; } = setup;
        public volatile bool Dispatched;
        public volatile bool Responded;
        public bool AcceptsExtension => Dispatched && !Responded && !Reply.Task.IsCompleted &&
            Turn is { Cancellation.IsCancellationRequested: false };
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(JsonElement result)
        {
            decode(result);
            Reply.TrySetResult();
        }
    }

    public SessionConfigurations Configurations { get; }

    readonly IncomingFrames reader;
    readonly Stream output;
    readonly AcpClientOptions options;
    readonly SemaphoreSlim writes = new(1, 1);
    readonly CancellationTokenSource stop = new();
    readonly Lock gate = new();
    readonly PendingPermissions permissions = new();
    readonly Task pump;
    // The server replies by RPC ID, but sends updates and permissions by session.
    // Reserve the empty slot for session/new until its reply identifies the new session.
    // A read-only session/list has no slot: all of its data comes back by RPC ID.
    readonly Dictionary<long, Pending> pending = [];
    readonly Dictionary<string, Pending> bySession = new(StringComparer.Ordinal);
    // An extension can outlive the original prompt reply. Don't start another operation on
    // that ID until it settles, and never replace the prompt's update/permission routing.
    readonly HashSet<string> promptExtensions = new(StringComparer.Ordinal);
    readonly Dictionary<string, AgentTurn> agentTurns = new(StringComparer.Ordinal);
    Exception? closed;
    long sequence;

    public Connection(Stream input, Stream output, AcpClientOptions options)
    {
        reader = new IncomingFrames(input, options.MaxIncomingFrameBytes);
        this.output = output;
        this.options = options;
        Configurations = new(stop.Token);
        pump = ReadAsync();
    }

    public async Task<TResponse> CallAsync<TRequest, TResponse>(string method, TRequest request,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TResponse> responseType,
        CancellationToken cancellationToken, Turn? turn = null, SessionSetup? setup = null,
        SessionRegistration? session = null, SessionRegistration? promptSession = null)
    {
        Pending? call = null, promptOwner = null;
        string? slot = request is DeleteSessionRequest deletion ? deletion.SessionId :
            setup == null ? session?.Id : setup.SessionId ?? string.Empty;
        bool sent = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = JsonSerializer.SerializeToNode(request, requestType);
            TResponse response = default!;
            // A new ID becomes known only on reply. Check it and register it atomically
            // with respect to other callers reserving that ID, including for deletion.
            void Open(string id, SessionStart initial, SessionConfigOption[]? config, JsonElement? rawModes)
            {
                var modes = SessionModes.FromSetup(rawModes, setup!.EarlyModes.GetValueOrDefault(id));
                lock (gate)
                {
                    if (initial is NewSessionResponse && bySession.GetValueOrDefault(id) is { Reply.Task.IsCompleted: false })
                        throw new InvalidDataException("Agent assigned an ACP session ID with a pending operation.");
                    Configurations.Open(id, config, modes, setup);
                }
                options.OnEvent?.Invoke(new SessionOpened(id, initial) { ConfigOptions = setup.Opened!.Options, Modes = modes });
            }
            // Apply the reply on the reader, before it can consume a newer notification.
            void Decode(JsonElement result)
            {
                response = result.Deserialize(responseType) ?? throw new JsonException($"Missing result for {method}.");
                switch (response)
                {
                    case NewSessionResponse created:
                        Open(created.SessionId, created, created.ConfigOptions, created.Modes);
                        break;
                    case LoadSessionResponse loaded when request is LoadSessionRequest load:
                        Open(load.SessionId, loaded, loaded.ConfigOptions, loaded.Modes);
                        break;
                    case ResumeSessionResponse resumed when request is ResumeSessionRequest resume:
                        Open(resume.SessionId, resumed, resumed.ConfigOptions, resumed.Modes);
                        break;
                    case ForkSessionResponse forked when request is ForkSessionRequest source:
                        lock (gate)
                        {
                            if (string.IsNullOrWhiteSpace(forked.SessionId) || Configurations.IsOpen(forked.SessionId) ||
                                bySession.ContainsKey(forked.SessionId))
                                throw new InvalidDataException("Agent did not assign a distinct, unused fork ID.");
                        }
                        options.OnEvent?.Invoke(new SessionForked(source.SessionId, forked));
                        break;
                    case DeleteSessionResponse deleted when request is DeleteSessionRequest delete:
                        options.OnEvent?.Invoke(new SessionDeleted(delete.SessionId, deleted));
                        break;
                    case ListSessionsResponse page:
                        options.OnEvent?.Invoke(new SessionsListed(page));
                        break;
                    case SetSessionConfigOptionResponse updated when request is SetSessionConfigOptionRequest set:
                        Configurations.Replace(set.SessionId, updated.ConfigOptions);
                        options.OnEvent?.Invoke(new SessionConfigurationSet(set.SessionId, updated));
                        break;
                    case CloseSessionResponse when request is CloseSessionRequest close:
                        Configurations.Close(close.SessionId);
                        options.OnEvent?.Invoke(new SessionClosed(close.SessionId));
                        break;
                    case PromptResponse prompt when turn != null:
                        options.OnEvent?.Invoke(new PromptReplied(turn.SessionId, prompt));
                        break;
                }
            }
            AgentTurn? expired = null;
            lock (gate)
            {
                if (closed != null) throw new IOException("ACP connection closed.", closed);
                session?.EnsureOpen();
                if (slot != null && (bySession.ContainsKey(slot) || promptExtensions.Contains(slot)))
                    throw new InvalidOperationException("An overlapping request needs a different session ID.");
                if (promptSession != null)
                {
                    promptSession.EnsureOpen();
                    promptOwner = bySession.GetValueOrDefault(promptSession.Id);
                    if (promptOwner is not { AcceptsExtension: true })
                        throw new InvalidOperationException("A dispatched, active client prompt is required.");
                    if (!promptExtensions.Add(promptSession.Id))
                        throw new InvalidOperationException("A prompt extension is already pending on this session.");
                }
                // Validate against the latest successful setup while reserving the session slot.
                if (request is SetSessionModeRequest mode &&
                    !Configurations.ModeSnapshot(session!).AvailableModes.Any(choice => choice.Id == mode.ModeId))
                    throw new NotSupportedException("The session did not advertise that mode.");
                if (request is DeleteSessionRequest delete && Configurations.IsOpen(delete.SessionId))
                    throw new InvalidOperationException("Close the session before deleting it.");
                call = new Pending(++sequence, turn, Decode, setup);
                pending.Add(call.Id, call);
                if (slot != null)
                {
                    bySession.Add(slot, call);
                    agentTurns.Remove(slot, out expired);
                }
            }
            expired?.Dispose();
            await SendAsync(() => new JsonObject { ["id"] = call.Id, ["method"] = method, ["params"] = args },
                cancellationToken, call, promptOwner).ConfigureAwait(false);
            sent = true;
            await call.Reply.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch (OperationCanceledException ex) when (call != null)
        {
            if (sent && turn != null && cancellationToken.IsCancellationRequested)
                await CancelAndDrainAsync(call, turn.SessionId).ConfigureAwait(false);
            else if (call.Dispatched) Close(ex);
            throw;
        }
        finally
        {
            if (call != null)
            {
                lock (gate)
                {
                    pending.Remove(call.Id);
                    if (slot != null) bySession.Remove(slot);
                    if (promptSession != null) promptExtensions.Remove(promptSession.Id);
                }
            }
            turn?.Updates.Writer.TryComplete();
        }
    }

    async Task CancelAndDrainAsync(Pending call, string sessionId)
    {
        if (call.Reply.Task.IsCompleted) return;
        // Keep only this session's slot occupied until its original prompt reply arrives.
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var cancel = new CancelNotification { SessionId = sessionId };
            await SendAsync(() => new JsonObject
            {
                ["method"] = AcpMethods.SessionCancel,
                ["params"] = JsonSerializer.SerializeToNode(cancel, AcpJson.Default.CancelNotification)
            }, grace.Token).ConfigureAwait(false);
            await call.Reply.Task.WaitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (AcpException) { /* A JSON-RPC error also drains the original request. */ }
        catch (Exception ex) { Close(ex); }
    }

    async Task ReadAsync()
    {
        try
        {
            while (await reader.ReadAsync(stop.Token).ConfigureAwait(false) is { } frame)
            {
                if (frame.GetProperty("jsonrpc").GetString() != "2.0") throw new JsonException("Expected JSON-RPC 2.0.");
                bool hasId = frame.TryGetProperty("id", out var id);
                // Reverse requests have their own ID space: method takes precedence over id.
                if (frame.TryGetProperty("method", out var method))
                {
                    if (hasId)
                        await AnswerAsync(frame, id, method.GetString()).ConfigureAwait(false);
                    else if (method.GetString() == AcpMethods.SessionUpdate)
                        OnUpdate(frame.GetProperty("params"));
                    else if (method.GetString() is { } name)
                    {
                        frame.TryGetProperty("params", out var payload);
                        var notification = new ExtensionNotification(name, payload);
                        if (options.AgentTurnPermissions is { } adapter)
                            foreach (var sessionId in adapter.RevokedSessions(notification)) EndAgentTurn(sessionId);
                        options.OnEvent?.Invoke(notification);
                    }
                    continue;
                }
                Pending? call;
                lock (gate) call = hasId ? pending.GetValueOrDefault(id.GetInt64()) : null;
                if (call == null || !call.Dispatched || call.Reply.Task.IsCompleted)
                    throw new InvalidDataException("Unexpected ACP response ID.");
                call.Responded = true;
                bool failed = frame.TryGetProperty("error", out var error);
                if (failed == frame.TryGetProperty("result", out var result))
                    throw new JsonException("Expected either result or error.");
                if (call.Turn != null) permissions.Invalidate(call.Turn.SessionId);
                if (failed)
                {
                    error.TryGetProperty("data", out var data);
                    call.Reply.TrySetException(new AcpException(error.GetProperty("code").GetInt32(),
                        error.GetProperty("message").GetString() ?? "ACP error") { ErrorData = data });
                }
                else call.Complete(result);
            }
            Close(new EndOfStreamException("Agent disconnected."));
        }
        catch (Exception ex) { Close(ex); }
        finally
        {
            // A pending decision can still check its scope on the writer during shutdown.
            AgentTurn[] expired;
            lock (gate)
            {
                expired = [.. agentTurns.Values];
                agentTurns.Clear();
            }
            foreach (var turn in expired) turn.Dispose();
            // Disposal can run on another thread. Only the reader emits observations.
            options.OnEvent?.Invoke(new ConnectionEnded(closed is ObjectDisposedException ? null : closed));
        }
    }

    Pending? ForSession(string sessionId)
    {
        lock (gate)
        {
            var call = bySession.GetValueOrDefault(sessionId) ?? bySession.GetValueOrDefault(string.Empty);
            return call is { Dispatched: true, Reply.Task.IsCompleted: false } ? call : null;
        }
    }

    async Task AnswerAsync(JsonElement frame, JsonElement id, string? method)
    {
        if (id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
            throw new JsonException("Expected string or numeric ACP request ID.");
        var reply = new JsonObject { ["id"] = JsonNode.Parse(id.GetRawText()) };
        if (method == AcpMethods.SessionRequestPermission)
        {
            var request = frame.GetProperty("params").Deserialize(AcpJson.Default.RequestPermissionRequest)
                ?? throw new JsonException("Missing permission request.");
            var turn = ForSession(request.SessionId)?.Turn;
            if (turn != null && !turn.Cancellation.IsCancellationRequested && options.RequestPermissionAsync != null)
            {
                var context = turn.Tools.Describe(request);
                permissions.Enqueue(context, turn.Cancellation, stop.Token, ct => DecideAsync(context, reply, ct));
                return;
            }
            if (turn == null && options.AgentTurnPermissions != null)
            {
                AgentTurn? agent;
                CancellationToken lifetime;
                lock (gate)
                {
                    agent = agentTurns.GetValueOrDefault(request.SessionId);
                    lifetime = agent?.Cancellation ?? default;
                }
                if (agent != null && agent.Tools.Describe(request) is { Invocation: not null } context)
                {
                    permissions.Enqueue(context, lifetime, stop.Token, ct => DecideAsync(context, reply, ct, agent));
                    return;
                }
            }
            PermissionReply(reply, null);
        }
        else reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
        await SendAsync(() => reply, stop.Token).ConfigureAwait(false);
    }

    static JsonObject PermissionReply(JsonObject reply, string? choice)
    {
        var result = new RequestPermissionResponse
        {
            Outcome = choice == null ? new CancelledPermissionOutcome() : new SelectedPermissionOutcome { OptionId = choice }
        };
        reply["result"] = JsonSerializer.SerializeToNode(result, AcpJson.Default.RequestPermissionResponse);
        return reply;
    }

    async Task DecideAsync(PermissionContext context, JsonObject reply, CancellationToken ct, AgentTurn? agent = null)
    {
        try
        {
            var offered = context.Request.Options;
            var ids = offered.Select(option => option.OptionId).ToHashSet(StringComparer.Ordinal);
            string? choice = null;
            if (!ct.IsCancellationRequested && ids.Count == offered.Length)
            {
                try
                {
                    if (agent == null)
                        choice = await options.RequestPermissionAsync!(context, ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
                    else if (offered.Where(o => o.Kind == "allow_once").ToArray() is [{ OptionId: var once }] &&
                        !string.IsNullOrWhiteSpace(once) && await options.AgentTurnPermissions!.AllowOnceAsync(agent.Id, context, ct)
                            .AsTask().WaitAsync(ct).ConfigureAwait(false))
                        choice = once;
                }
                catch (OperationCanceledException) { /* Decline an interrupted decision. */ }
            }
            // Recheck under the writer: a cancellation, tool update or terminal reply may
            // have invalidated this decision while it waited behind another message.
            await SendAsync(() => PermissionReply(reply,
                !ct.IsCancellationRequested && choice != null && ids.Contains(choice) &&
                (agent == null || IsCurrent(context.Request.SessionId, agent)) ? choice : null), stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { Close(ex); }
    }

    bool IsCurrent(string sessionId, AgentTurn agent)
    {
        lock (gate) return agentTurns.GetValueOrDefault(sessionId) == agent;
    }

    void EndAgentTurn(string sessionId)
    {
        AgentTurn? expired;
        lock (gate) agentTurns.Remove(sessionId, out expired);
        expired?.Dispose();
    }

    PendingTools? TrackAgentTurn(IAgentTurnPermissions adapter, SessionNotification update)
    {
        var id = update.SessionId;
        if (!Configurations.IsOpen(id)) return null;
        AgentTurn? prior;
        lock (gate) prior = agentTurns.GetValueOrDefault(id);
        var turnId = adapter.TrackTurn(prior?.Id, update);
        if (prior?.Id == turnId) return prior?.Tools;
        EndAgentTurn(id);
        if (turnId == null || string.IsNullOrWhiteSpace(turnId.TurnId)) return null;
        lock (gate)
        {
            // A host request may have claimed the session while the adapter examined the update.
            if (bySession.GetValueOrDefault(id) is { Reply.Task.IsCompleted: false }) return null;
            var agent = new AgentTurn(turnId);
            agentTurns.Add(id, agent);
            return agent.Tools;
        }
    }

    void OnUpdate(JsonElement args)
    {
        var update = args.Deserialize(AcpJson.Default.SessionNotification) ?? throw new JsonException("Missing update.");
        var call = ForSession(update.SessionId);
        var setup = call?.Setup;
        if (update.Update is ConfigOptionUpdate config)
            Configurations.Replace(update.SessionId, config.ConfigOptions, setup);
        else if (update.Update is CurrentModeUpdate mode)
            Configurations.UpdateMode(update.SessionId, mode.CurrentModeId, setup);
        bool reopening = setup?.SessionId == update.SessionId;
        bool loading = reopening && !setup!.Resuming;
        var turn = call?.Turn;
        // Invalidate stale approval context before a callback can act on the new state.
        var tools = turn != null && options.RequestPermissionAsync != null ? turn.Tools : null;
        if (!reopening && turn == null && options.AgentTurnPermissions is { } adapter)
            tools = TrackAgentTurn(adapter, update);
        if (tools?.Observe(update.Update, args.GetProperty("update")) is { } changedId)
            permissions.Invalidate(update.SessionId, changedId);
        var scope = loading ? UpdateScope.DuringLoad : reopening ? UpdateScope.DuringResume :
            turn != null ? UpdateScope.DuringPrompt : UpdateScope.OutsidePrompt;
        options.OnEvent?.Invoke(new SessionUpdateReceived(update, scope));
        if (loading) setup!.OnReplay?.Invoke(update);
        options.OnSessionUpdate?.Invoke(update);
        if (turn == null || turn.Cancellation.IsCancellationRequested) return;
        if (!turn.Updates.Writer.TryWrite(update))
            throw new IOException("The prompt consumer fell behind the ACP update stream.");
    }

    async Task SendAsync(Func<JsonObject> create, CancellationToken cancellationToken, Pending? request = null,
        Pending? promptOwner = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
        await writes.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            var message = create();
            message["jsonrpc"] = "2.0";
            byte[] line = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            // The prompt may have finished or been cancelled while we waited for the writer.
            if (promptOwner is { AcceptsExtension: false })
                throw new InvalidOperationException("The prompt ended before extension dispatch.");
            if (request != null) request.Dispatched = true;
            await output.WriteAsync(line, lifetime.Token).ConfigureAwait(false);
            await output.FlushAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (promptOwner == null || request!.Dispatched) { Close(ex); throw; }
        finally { writes.Release(); }
    }

    void Close(Exception reason)
    {
        lock (gate)
        {
            if (closed != null) return;
            closed = reason;
            foreach (var call in pending.Values) call.Reply.TrySetException(reason);
        }
        stop.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        Close(new ObjectDisposedException(nameof(AcpClient)));
        try { await pump.ConfigureAwait(false); }
        finally { await permissions.DisposeAsync().ConfigureAwait(false); }
    }
}
