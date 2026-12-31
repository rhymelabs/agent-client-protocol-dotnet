using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Acp;
using Acp.Kiro;
using Acp.Protocol;
using static Coordination.Evidence;

namespace Coordination;

// Shared by both CLI processes. Only selected observations live in memory; never log the queue.
internal sealed class Trial(string workspace, Action<string> log) : IDisposable
{
    readonly CancellationTokenSource deadline = new(TimeSpan.FromMinutes(12));
    readonly ConcurrentQueue<object> events = new();
    readonly Channel<bool> changed = Channel.CreateBounded<bool>(1);
    int starts, prompts, active, failures;
    string? stopped;
    public string Workspace => workspace;
    public CancellationToken Token => deadline.Token;
    public Review Review { get; } = new(workspace);
    public KiroSessionMonitor Monitor { get; private set; } = null!;
    public string Stage { get; private set; } = "initialize";
    public int Mark => events.Count;
    public object[] Since(int mark) => events.Skip(mark).ToArray();
    public void Report(string line) => log(line);

    public AcpClientOptions Options()
    {
        Monitor = new KiroSessionMonitor(item =>
        {
            switch (item)
            {
                case KiroTurn { Phase: KiroTurnPhase.Started }:
                    Interlocked.Increment(ref active);
                    if (Interlocked.Increment(ref starts) >= 24) Stop("turn limit");
                    break;
                case KiroTurn { Phase: KiroTurnPhase.Ended, StartScope: not null }:
                    Interlocked.Decrement(ref active);
                    break;
                case KiroTurn { Phase: KiroTurnPhase.ObservationLost }: Stop("lost turn"); break;
                case KiroModelEvent: Stop("model routing or fallback"); break;
                case KiroWorkflowEvent: Stop("unexpected workflow"); break;
            }
            if (item is KiroTurn or KiroPeerMessage or KiroPeerSend or KiroSteeringInjected or KiroConductorState)
                Record(item.Value!);
        });
        return Review.Options with { OnEvent = Observe };
    }

    void Record(object item)
    {
        events.Enqueue(item);
        changed.Writer.TryWrite(true); // Coalesce signals, never the observations themselves.
    }

    void Observe(AcpEvent item)
    {
        // Only correlate a diagnostic with a failure emitted by this same frame. An orphan
        // patch must not retroactively reclassify a previous failure with the same tool ID.
        int before = Mark;
        Monitor.Observe(item);
        if (item is SessionUpdateReceived { Scope: UpdateScope.DuringPrompt, Notification: var note } &&
            note.Update is ToolCallUpdateNotification { Status: "failed", RawOutput: { ValueKind: JsonValueKind.Object } output } patch &&
            output.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
            Since(before).OfType<KiroPeerSend>().ToArray() is [{ Phase: KiroPeerSendPhase.ToolFailed } failed] &&
            failed.SessionId == note.SessionId && failed.ToolCallId == patch.ToolCallId &&
            message.ValueEquals($"Failed to send message: Not authorized to target session '{failed.RecipientSessionId}'."))
            Record(new TargetRefusal(note.SessionId, patch.ToolCallId, failed.RecipientSessionId));
    }

    void Stop(string reason)
    {
        Interlocked.CompareExchange(ref stopped, reason, null);
        _ = deadline.CancelAsync();
    }

    public void Begin(string stage)
    {
        Token.ThrowIfCancellationRequested();
        Stage = stage;
        log($"BEGIN {stage}");
    }

    // A missing observation fails this check, not unrelated experiments. Protocol errors,
    // safety preconditions, timeouts and budget exhaustion stop the run without a retry.
    public void Check(string label, Action assertion)
    {
        try { assertion(); log($"PASS {label}"); }
        catch (CheckFailed e) { failures++; log($"FAIL {label}: {e.Message}"); }
    }

    public async Task<string> Prompt(IAsyncEnumerable<PromptEvent> stream)
    {
        Token.ThrowIfCancellationRequested();
        Require(Interlocked.Increment(ref prompts) <= 10, "prompt limit");
        var answer = new StringBuilder();
        bool complete = false;
        await foreach (var item in stream)
        {
            if (item is SessionNotification { Update: AgentMessageChunk { Content: TextContent text } }) answer.Append(text.Text);
            if (item is PromptResponse response) complete = response.StopReason == "end_turn";
        }
        Require(complete, "prompt did not end normally");
        return answer.ToString().Trim();
    }

    public async Task<object[]> Settle(int mark, Func<object[], bool>? ready = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        object[] sample;
        try
        {
            while (true)
            {
                limit.Token.ThrowIfCancellationRequested();
                sample = Since(mark);
                if (Volatile.Read(ref active) == 0 && (ready == null || ready(sample)))
                {
                    if (ready != null) break;
                    // A link or restore has no required wake. Only drain optional observations here.
                    await Task.Delay(1500, limit.Token);
                    if (Mark == mark + sample.Length && Volatile.Read(ref active) == 0) break;
                    continue;
                }
                await changed.Reader.ReadAsync(limit.Token);
            }
        }
        catch (OperationCanceledException) when (!Token.IsCancellationRequested)
        {
            throw new CheckFailed("timed out waiting for phase evidence");
        }
        finally { Review.Hops = []; }
        log($"  turns={sample.OfType<KiroTurn>().Count(t => t.Phase == KiroTurnPhase.Started)} " +
            $"attempts={sample.OfType<KiroPeerSend>().Count(s => s.Phase == KiroPeerSendPhase.Attempted)} " +
            $"notices={sample.OfType<KiroPeerMessage>().Count()} steering={sample.OfType<KiroSteeringInjected>().Count()} " +
            $"failedTools={sample.OfType<KiroPeerSend>().Count(s => s.Phase == KiroPeerSendPhase.ToolFailed)} " +
            $"unmatchedDeclinesSoFar={Review.Declined}");
        return sample;
    }

    public void Finish()
    {
        Token.ThrowIfCancellationRequested();
        Require(failures == 0, $"{failures} failed checks");
        log("PASS coordination contract");
    }

    public void Dispose()
    {
        deadline.Dispose();
        var amounts = events.OfType<KiroTurn>().Where(t => t.Phase == KiroTurnPhase.Ended)
            .SelectMany(t => t.Completion?.PromptTurnSummaries ?? []).Where(a => a.Unit == "credit").ToArray();
        log($"prompts={prompts} starts={starts} unmatchedDeclines={Review.Declined} " +
            $"reportedCreditEntries={amounts.Length} reportedCredits={amounts.Sum(a => a.Usage)} stop={stopped ?? "-"}");
    }
}
