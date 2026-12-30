namespace Acp;

// Only the reader manipulates this list. Each decision has a separate lifetime so a
// replacement tool call can revoke its outstanding question without cancelling the prompt.
internal sealed class PendingPermissions : IAsyncDisposable
{
    sealed record Decision(string SessionId, string ToolCallId, CancellationTokenSource Lifetime, Task Reply);
    readonly List<Decision> pending = [];

    public void Enqueue(PermissionContext context, CancellationToken turn, CancellationToken disconnected,
        Func<CancellationToken, Task> answer)
    {
        RetireCompleted();
        if (pending.Count >= 64) throw new IOException("Too many pending permission requests.");
        var request = context.Request;
        var previous = pending.FindLast(item => item.SessionId == request.SessionId)?.Reply ?? Task.CompletedTask;
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(turn, disconnected);
        pending.Add(new(request.SessionId, request.ToolCall.ToolCallId, lifetime, RunAsync()));

        async Task RunAsync()
        {
            // Never run host code on the reader, even if the previous decision already finished.
            await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await answer(lifetime.Token).ConfigureAwait(false);
        }
    }

    public void Invalidate(string sessionId, string? toolCallId = null)
    {
        RetireCompleted();
        foreach (var item in pending)
            if (item.SessionId == sessionId && (toolCallId == null || item.ToolCallId == toolCallId))
                item.Lifetime.Cancel();
    }

    void RetireCompleted() => pending.RemoveAll(item =>
    {
        if (!item.Reply.IsCompleted) return false;
        item.Lifetime.Dispose();
        return true;
    });

    public async ValueTask DisposeAsync()
    {
        // The connection has stopped and the reader can no longer enqueue decisions.
        await Task.WhenAll(pending.Select(item => item.Reply)).ConfigureAwait(false);
        RetireCompleted();
    }
}
