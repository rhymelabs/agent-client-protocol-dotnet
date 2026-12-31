#if PACKAGED
using System.Collections.Concurrent;
using System.Text;
using Acp;
using Acp.Kiro;
using Acp.Protocol;
using static Coordination.Evidence;
using static Coordination.LiveWorkflow;
using static Coordination.WorkflowChecks;

namespace Coordination;

// Separate from the workflow probe: a fresh session has no effective fork point in Kiro.
public class LiveSteering
{
    [Test]
    public async Task Steering_and_populated_fork()
    {
        Skip.Unless(Environment.GetEnvironmentVariable("KIRO_LIVE_COORDINATION") == "steering-untrusted", "No live steering authorization");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        var root = Directory.CreateTempSubdirectory("acp-steering-");
        if (OperatingSystem.IsMacOS() && root.FullName.StartsWith("/var/", StringComparison.Ordinal))
            root = new DirectoryInfo("/private" + root.FullName);
        var workspace = root.CreateSubdirectory("workspace");
        var home = root.CreateSubdirectory("home");
        var report = Directory.CreateDirectory("TestResults");
        using var log = new StreamWriter(Path.Combine(report.FullName, $"steering-{Guid.NewGuid():N}.txt")) { AutoFlush = true };
        void Log(string line) { log.WriteLine(line); Console.WriteLine(line); }
        var observations = new ConcurrentQueue<object>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? source = null;
        var monitor = new KiroSessionMonitor(item =>
        {
            if (item is KiroModelEvent or KiroWorkflowEvent or KiroTurn { Phase: KiroTurnPhase.ObservationLost })
                _ = deadline.CancelAsync();
            if (item is KiroTurn { Phase: KiroTurnPhase.Started } turn &&
                (turn.SessionId != source || turn.StartScope != UpdateScope.DuringPrompt || !started.TrySetResult()))
                _ = deadline.CancelAsync();
            if (item is KiroTurn or KiroSteeringQueued or KiroSteeringCleared or KiroSteeringInjected or SessionForked)
                observations.Enqueue(item.Value!);
        });
        var options = new AcpClientOptions
        {
            OnEvent = item =>
            {
                monitor.Observe(item);
                if (item is SessionUpdateReceived { Notification.Update: ToolCall or ToolCallUpdateNotification })
                    _ = deadline.CancelAsync();
            }
        };
        try
        {
            var agent = Path.Combine(home.CreateSubdirectory("agents").FullName, Agent + ".json");
            File.WriteAllText(agent, Definition);
            Log("BEGIN untrusted scratch; no approval handlers");
            await LiveCoordination.WithCli(workspace.FullName, home.FullName, false, options, ct, async client =>
            {
                Require(client.Agent.AgentCapabilities is { LoadSession: true, SessionCapabilities: { } caps } &&
                    caps.TryGetProperty("fork", out var capability) && capability.ValueKind == System.Text.Json.JsonValueKind.Object,
                    "missing fork or load capability");
                var session = await client.CreateKiroSessionAsync(workspace.FullName, new(false, false, false, false, false), ct);
                source = session.Id;
                await session.SetKiroModeAsync(Agent, ct);
                var pin = await session.SelectKiroModelAsync(Model, Effort, ct);
                Require(session.GetKiroConfiguration() is { Mode.CurrentValue: Agent, MemoryReflection.CurrentValue: "off" } &&
                    File.ReadAllText(agent) == Definition && !workspace.EnumerateFileSystemInfos().Any(), "pre-prompt checks failed");
                Log("PASS mode, model and effort readback");
                var marker = "MARK-" + Guid.NewGuid().ToString("N")[..10];
                string instruction = $"Use no tools. Reply only with this exact marker: {marker}";
                Log("BEGIN one prompt");
                var prompt = pin.PromptAsync(instruction, ct).ToArrayAsync(ct).AsTask();
                await Task.WhenAny(prompt, started.Task).WaitAsync(ct);
                bool queued = false, cleared = false;
                string? message = null;
                if (!prompt.IsCompleted && started.Task.IsCompletedSuccessfully)
                {
                    try
                    {
                        var steer = await session.SteerKiroAsync("Keep the same marker unchanged. Do not use tools.", ct);
                        message = steer.MessageId;
                        queued = steer.Queued;
                        Log(queued ? "PASS steer queued reply" : "OBSERVE steer not queued");
                        if (queued && !prompt.IsCompleted)
                        {
                            var clear = await session.ClearKiroSteeringAsync(ct);
                            cleared = clear.Cleared && clear.MessageIds.Contains(message);
                            Log(cleared ? "PASS matching clear reply" : "OBSERVE no matching clear reply");
                        }
                    }
                    catch (AcpException error) { Log($"OBSERVE steering RPC error {error.Code}"); }
                    catch (InvalidOperationException) { Log("OBSERVE no active prompt at dispatch"); }
                }
                var replies = await prompt;
                Require(replies.LastOrDefault() is PromptResponse { StopReason: "end_turn" }, "unexpected prompt outcome");
                var output = new StringBuilder();
                foreach (var item in replies)
                    if (item is SessionNotification { Update: AgentMessageChunk { Content: TextContent text } }) output.Append(text.Text);
                Require(output.ToString().Trim() == marker, "missing marker in response");
                SingleTurn(observations.ToArray(), source, UpdateScope.DuringPrompt);
                var queueReport = observations.OfType<KiroSteeringQueued>().Any(q => q.SessionId == source && q.MessageId == message);
                var clearReport = observations.OfType<KiroSteeringCleared>().Any(c => c.SessionId == source && c.MatchedQueuedMessageIds.Contains(message!));
                var injected = observations.OfType<KiroSteeringInjected>().Any(i => i.SessionId == source && i.MessageId == message);
                Log($"PASS matched prompt and marker; queue report={queueReport}; clear report={clearReport}; injection={injected}");
                var fork = await session.ForkAsync(workspace.FullName, ct);
                Require(observations.OfType<SessionForked>().ToArray() is [var notice] && notice.SourceSessionId == source &&
                    notice.Response.SessionId == fork.SessionId && source != fork.SessionId, "unconfirmed fork identity");
                Log("PASS populated fork acknowledgment");
                var history = new StringBuilder();
                var copy = await client.LoadSessionAsync(fork.SessionId, workspace.FullName, note =>
                {
                    if (note.SessionId == fork.SessionId && note.Update is AgentMessageChunk { Content: TextContent text })
                        history.Append(text.Text);
                }, ct);
                Require(copy.Id == fork.SessionId && !session.IsClosed && history.ToString().Trim() == marker,
                    "missing original assistant marker on fork replay");
                Log("PASS loaded fork replayed the marker");
                Require(queued && queueReport && cleared && clearReport && !injected, "missing queue/clear evidence or observed injection");
                return true;
            });
            ct.ThrowIfCancellationRequested();
            Require(!workspace.EnumerateFileSystemInfos().Any(), "scratch workspace changed");
            Log("PASS steering and fork contract");
        }
        catch (Exception error)
        {
            var reason = error switch
            {
                CheckFailed check => check.Message,
                AcpException rpc => $"ACP error {rpc.Code}",
                _ => error.GetType().Name
            };
            Log($"STOP {reason}");
            throw new CheckFailed(reason);
        }
        finally { root.Delete(recursive: true); }
    }
}
#endif
