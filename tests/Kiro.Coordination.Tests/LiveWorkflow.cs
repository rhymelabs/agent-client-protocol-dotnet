#if PACKAGED
using System.Collections.Concurrent;
using Acp;
using Acp.Kiro;
using Acp.Protocol;
using static Coordination.Evidence;
using static Coordination.WorkflowChecks;

namespace Coordination;

// Explicit, billable package check. One CLI launch, one invocation, no client prompts or approvals.
public class LiveWorkflow
{
    internal const string Model = "claude-opus-5.5", Effort = "high";
    internal const string Definition = $$$"""
        {"name":"{{{Agent}}}","description":"Text-only SDK check","tools":[],"resources":[],"hooks":[],
         "includeMcpJson":false,"includePowers":false,"prompt":"Do not use tools. Respond only with the requested marker. For a workflow notification, reply only ACK."}
        """;

    [Test]
    public async Task Workflow_contract()
    {
        Skip.Unless(Environment.GetEnvironmentVariable("KIRO_LIVE_COORDINATION") == "workflow-untrusted", "No live workflow authorization");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        var observations = new ConcurrentQueue<object>();
        var completion = new TaskCompletionSource<KiroWorkflowRunCompleted>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? stopped = null, parent = null, workflow = null;
        int starts = 0;
        var root = Directory.CreateTempSubdirectory("acp-workflow-");
        if (OperatingSystem.IsMacOS() && root.FullName.StartsWith("/var/", StringComparison.Ordinal))
            root = new DirectoryInfo("/private" + root.FullName);
        var workspace = root.CreateSubdirectory("workspace");
        var home = root.CreateSubdirectory("home");
        var report = Directory.CreateDirectory("TestResults");
        using var log = new StreamWriter(Path.Combine(report.FullName, $"workflow-{Guid.NewGuid():N}.txt")) { AutoFlush = true };
        void Log(string line) { log.WriteLine(line); Console.WriteLine(line); }
        void Stop(string reason)
        {
            Interlocked.CompareExchange(ref stopped, reason, null);
            _ = deadline.CancelAsync();
        }
        var monitor = new KiroSessionMonitor(item =>
        {
            if (item is KiroModelEvent or KiroTurn { Phase: KiroTurnPhase.ObservationLost }) Stop("model change or lost turn");
            if (item is not KiroTurn turn) return;
            if (turn.Phase == KiroTurnPhase.Started && (Volatile.Read(ref workflow) == null || Interlocked.Increment(ref starts) > 3))
                Stop("unexpected turn or turn limit");
            observations.Enqueue(turn);
            if (turn.SessionId == parent && turn.Phase == KiroTurnPhase.Ended) wake.TrySetResult();
        });
        var options = new AcpClientOptions
        {
            OnEvent = item =>
            {
                monitor.Observe(item);
                if (item is SessionUpdateReceived { Notification.Update: ToolCall or ToolCallUpdateNotification })
                    Stop("unexpected tool activity");
                if (item is not ExtensionNotification note || note.GetKiroWorkflowNotification() is not KiroWorkflowLifecycle life) return;
                if (life.WorkflowId != Volatile.Read(ref workflow) || life.ParentSessionId != parent) Stop("unexpected workflow");
                observations.Enqueue(life);
                if (life is KiroWorkflowRunCompleted end) completion.TrySetResult(end);
            }
        };
        try
        {
            var marker = "CHECK-" + Guid.NewGuid().ToString("N")[..10];
            var agent = Path.Combine(home.CreateSubdirectory("agents").FullName, Agent + ".json");
            var recipe = Path.Combine(home.CreateSubdirectory("workflows").FullName, Recipe + ".workflow.json");
            var plan = $$$"""
                {"name":"{{{Recipe}}}","description":"One text response","injectOriginalUserRequest":false,
                 "steps":[{"type":"step","id":"{{{Step}}}","agent":"{{{Agent}}}","modelId":"{{{Model}}}","effortLevel":"{{{Effort}}}",
                   "captureOutput":true,"prompt":"No tools. Reply with exactly {{{marker}}} and nothing else."}]}
                """;
            File.WriteAllText(agent, Definition);
            File.WriteAllText(recipe, plan);
            Log("BEGIN untrusted scratch; no approval handlers");
            var (runId, inspection) = await LiveCoordination.WithCli(workspace.FullName, home.FullName, false, options, ct, async client =>
            {
                var methods = client.Agent.GetKiroCapabilities().ExtensionMethods;
                var required = new[] { "new", "inspect", "load", "invoke", "listRecipes" };
                Require(required.All(m => methods.Contains("_kiro/workflow/" + m)), "missing workflow advertisement");
                Log("PASS workflow methods advertised");
                var session = await client.CreateKiroSessionAsync(workspace.FullName, new(false, false, false, false, false), ct);
                parent = session.Id;
                Require(session.GetKiroConfiguration().Mode?.Choices.Any(c => c.Value == Agent) == true,
                    "isolated agent unavailable");
                await session.SetKiroModeAsync(Agent, ct);
                await session.SelectKiroModelAsync(Model, Effort, ct);
                Log("PASS mode, model and effort readback");
                var recipes = await client.ListKiroWorkflowRecipesAsync(parent, ct);
                var matches = recipes.Recipes.Where(r => r.Name == Recipe).ToArray();
                Require(matches.Length == 1, "isolated recipe missing or ambiguous");
                Require(!matches[0].BuiltIn && matches[0].Source == recipe, "unexpected recipe source");
                Require(matches[0].ValidationError == null, "invalid isolated recipe");
                Log("PASS isolated recipe discovery");
                var created = await client.CreateKiroWorkflowAsync(new(parent, recipe), ct);
                Require(created.Warnings is null or [], "creation warning");
                Pending(parent, created.InitialState, created.Root);
                var id = created.InitialState.WorkflowId;
                Log("PASS created pending single step");
                var before = await client.InspectKiroWorkflowAsync(id, ct);
                Pending(parent, before.State, before.Root);
                var loaded = await client.LoadKiroWorkflowAsync(id, ct);
                Pending(parent, loaded.State, loaded.Root);
                Require(loaded.StepSessions.Count == 0 && observations.IsEmpty, "unexpected activity before invocation");
                Log("PASS inspect and load before invocation");
                await session.ConfirmKiroModelAsync(Model, Effort, ct);
                Require(session.GetKiroConfiguration().Mode?.CurrentValue == Agent, "mode changed");
                Require(session.GetKiroConfiguration().MemoryReflection?.CurrentValue == "off", "memory not confirmed off");
                Require(File.ReadAllText(agent) == Definition && File.ReadAllText(recipe) == plan &&
                    !workspace.EnumerateFileSystemInfos().Any(), "pre-invocation settings or fixture changed");
                Volatile.Write(ref workflow, id);
                Log("BEGIN one invocation");
                var invoked = await client.InvokeKiroWorkflowAsync(id, ct);
                Require(invoked.Status is "running" or "completed", "unexpected dispatch status");
                Log("PASS invocation reply");
                var terminal = await completion.Task.WaitAsync(ct);
                Require(terminal.Status == "completed", terminal.Status switch
                {
                    "paused" => "workflow paused", "failed" => "workflow failed", "aborted" => "workflow aborted",
                    _ => "unexpected workflow status"
                });
                Log("PASS reported run completion");
                var after = await client.InspectKiroWorkflowAsync(id, ct);
                await wake.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
                return (id, after);
            });
            ct.ThrowIfCancellationRequested();
            // WithCli has joined the reader. Include any contradictions received during the wake or shutdown.
            var final = observations.ToArray();
            Completed(parent!, runId, marker, inspection, final.OfType<KiroWorkflowLifecycle>().ToArray());
            var ended = SingleTurn(final, parent!, UpdateScope.OutsidePrompt);
            Require(ended.AgentInitiated == true && ended.AgentInitiatedReason == "workflow-complete-wake",
                "missing parent completion wake");
            Log("PASS worker ID, captured marker, ordered completion, final inspection and parent wake");
            Require(!workspace.EnumerateFileSystemInfos().Any(), "scratch workspace changed");
            Log($"PASS workflow contract; observed turns={starts}");
        }
        catch (Exception error)
        {
            string reason = stopped ?? (error switch
            {
                CheckFailed check => check.Message,
                AcpException rpc => $"ACP error {rpc.Code}",
                _ => error.GetType().Name
            });
            Log($"STOP {reason}; observed turns={starts}; workflow reports={observations.OfType<KiroWorkflowLifecycle>().Count()}");
            throw new CheckFailed(reason);
        }
        finally { root.Delete(recursive: true); }
    }
}
#endif
