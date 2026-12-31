using System.Diagnostics;
using Acp;
using Acp.Kiro;
using static Coordination.Evidence;

namespace Coordination;

// One TUnit case so no runner parallelism, filtering or per-test timeout can split the shared budget.
public class LiveCoordination
{
    const string Model = "claude-opus-5.5";
    const string Effort = "high";
    static readonly KiroSessionTools MessagingOnly = new(false, true, false, false, false);

#if PACKAGED
    [Test]
#endif
    public async Task Coordination_contract()
    {
        var mode = Environment.GetEnvironmentVariable("KIRO_LIVE_COORDINATION");
        Skip.Unless(mode is "trusted-scratch" or "untrusted-control", "No live Kiro authorization");
        bool trusted = mode == "trusted-scratch";
        var reports = Directory.CreateDirectory("TestResults");
        using var log = new StreamWriter(Path.Combine(reports.FullName, $"coordination-{Guid.NewGuid():N}.txt")) { AutoFlush = true };
        void Log(string line) { log.WriteLine(line); Console.WriteLine(line); }
        var root = Directory.CreateTempSubdirectory("acp-team-");
        try
        {
            // macOS Kiro reports a canonical workspaceRoot even when TMPDIR begins with /var/.
            if (OperatingSystem.IsMacOS() && root.FullName.StartsWith("/var/", StringComparison.Ordinal))
                root = new DirectoryInfo("/private" + root.FullName);
            using var trial = new Trial(root.CreateSubdirectory("workspace").FullName, Log);
            string home = root.CreateSubdirectory("home").FullName;
            try
            {
                if (trusted)
                {
                    trial.Begin("trusted disposable workspace");
                    var team = await WithClient(trial, home, true, client => Exercise(client, trial));
                    trial.Begin("restart");
                    await WithClient(trial, home, true, client => Restore(client, trial, team));
                }
                else
                {
                    var (send, mark) = await WithClient(trial, home, false, client => UntrustedControl(client, trial));
                    TargetDenied(send, trial.Since(mark), trial.Review.Declined);
                }
                trial.Begin("final checks");
                trial.Finish();
            }
            catch (Exception error)
            {
                // Never copy Kiro's errors, model output, session identifiers, paths or credentials into TUnit.
                string reason = error switch
                {
                    CheckFailed check => check.Message,
                    AcpException rpc => $"ACP error {rpc.Code}",
                    _ => error.GetType().Name
                };
                Log($"STOP {trial.Stage}: {reason}");
                throw new CheckFailed($"{trial.Stage}: {reason}");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    static Task<T> WithClient<T>(Trial trial, string home, bool trusted, Func<AcpClient, Task<T>> body) =>
        WithCli(trial.Workspace, home, trusted, trial.Options(), trial.Token, client =>
        {
            Require(client.Agent.AgentCapabilities is { LoadSession: true, SessionCapabilities: { } caps } &&
                caps.TryGetProperty("list", out _) && caps.TryGetProperty("close", out _) &&
                client.Agent.GetKiroCapabilities().ExtensionMethods.Contains("_kiro/session/recordRelationship"),
                "missing session capabilities");
            return body(client);
        });

    internal static async Task<T> WithCli<T>(string directory, string home, bool trusted, AcpClientOptions options,
        CancellationToken ct, Func<AcpClient, Task<T>> body)
    {
        var workspace = new DirectoryInfo(directory);
        Require(workspace.LinkTarget == null && !workspace.EnumerateFileSystemInfos().Any(), "expected empty scratch workspace");
        var start = new ProcessStartInfo("kiro-cli")
        {
            ArgumentList = { "acp", "--agent-engine=v3", "--auth-method=cli",
                trusted ? "--workspace-trust=trusted" : "--workspace-trust=untrusted" },
            WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["KIRO_HOME"] = home;
        start.Environment.Remove("KIRO_LIVE_COORDINATION");
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new CheckFailed("CLI launch failed");
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        void Kill()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* Already exited. */ }
        }
        using var registration = ct.Register(Kill);
        try
        {
            await using var client = await AcpClient.ConnectAsync(process.StandardOutput.BaseStream,
                process.StandardInput.BaseStream, options, ct);
            return await body(client);
        }
        finally
        {
            process.StandardInput.Close();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { Kill(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    sealed record Team(string A, string B, string C, Messaging Messages);

    static async Task<Participant> Open(AcpClient client, Trial trial, KiroSessionTools requested)
    {
        var session = await client.CreateKiroSessionAsync(trial.Workspace, requested, trial.Token);
        var selection = await session.SelectKiroModelAsync(Model, Effort, trial.Token);
        var actual = session.GetKiroSessionTools();
        // Some installations do not expose a cloud selector. Never grant creation permissions.
        Require(actual.Cloud != true && (actual with { Cloud = false }) == requested, $"unconfirmed session tool settings: {actual}");
        return new(session, selection);
    }

    static async Task<(KiroPeerRequest, int)> UntrustedControl(AcpClient client, Trial trial)
    {
        trial.Begin("untrusted linked peers, no approvals armed");
        var ct = trial.Token;
        var a = await Open(client, trial, MessagingOnly);
        var b = await Open(client, trial, MessagingOnly);
        await Link(client, trial, a.Id, b.Id, true);
        var mark = trial.Mark;
        var send = new KiroPeerRequest(a.Id, b.Id, $"IDLE {Guid.NewGuid():N}. No reply needed.");
        await trial.Prompt(a.Selection.PromptPeerMessageAsync(send, ct));
        await trial.Settle(mark, events => Ended(events, a.Id) && events.OfType<KiroPeerSend>().Any(s =>
            s.SessionId == a.Id && s.Phase == KiroPeerSendPhase.ToolFailed));
        await b.Session.CloseAsync(ct);
        await a.Session.CloseAsync(ct);
        return (send, mark);
    }

    static async Task<Team> Exercise(AcpClient client, Trial trial)
    {
        var ct = trial.Token;
        trial.Begin("create and pin three local sessions");
        var a = await Open(client, trial, MessagingOnly);
        var b = await Open(client, trial, MessagingOnly);
        var c = await Open(client, trial, MessagingOnly);
        Require(a.Id != b.Id && b.Id != c.Id && a.Id != c.Id, "duplicate session identity");
        await a.Session.SetKiroSessionToolAsync(KiroSessionTool.Awareness, true, ct);
        Require(a.Session.GetKiroSessionTools().Awareness == true && b.Session.GetKiroSessionTools().Awareness == false &&
            c.Session.GetKiroSessionTools().Awareness == false, "session selector isolation");
        var messages = new Messaging(trial, a, b, c);
        var team = new Team(a.Id, b.Id, c.Id, messages);
        await Graph(client, trial, team, false, false);
        trial.Begin("links, cycle and second parent");
        await Link(client, trial, team.A, team.B, true);
        await Graph(client, trial, team, true, false);
        Require(await client.RecordKiroRelationshipAsync(b.Id, a.Id, KiroRelationshipAction.Enable, ct)
            is KiroRelationshipRefused { Reason: "link_ineligible" }, "cycle not explicitly refused");
        Require(await client.RecordKiroRelationshipAsync(c.Id, b.Id, KiroRelationshipAction.Enable, ct)
            is KiroRelationshipRefused { Reason: "parent_conflict" }, "second parent not explicitly refused");
        await Graph(client, trial, team, true, false);
        await Link(client, trial, team.B, team.C, true);
        await Graph(client, trial, team, true, true);
        trial.Check("session graph and conflicts", () => Require(trial.Review.Declined == 0, "unexpected request during setup"));
        await messages.Idle();
        await messages.Busy();
        await messages.Relays();
        await c.Session.CloseAsync(ct);
        await b.Session.CloseAsync(ct);
        await a.Session.CloseAsync(ct);
        await Activate(client, trial);
        return team;
    }

    static async Task Activate(AcpClient client, Trial trial)
    {
        trial.Begin("Conductor on a fresh session");
        var ct = trial.Token;
        var d = await Open(client, trial, MessagingOnly with { Awareness = true });
        var mark = trial.Mark;
        await d.Session.SetKiroSessionToolAsync(KiroSessionTool.Conductor, true, ct);
        await trial.Settle(mark, _ => trial.Monitor.GetConductorState(d.Id) is { Enabled: true, Offered: true });
        var before = trial.Monitor.GetConductorState(d.Id);
        trial.Check("enabled and offered before activation", () => Require(
            before is { Enabled: true, Offered: true, Activated: not true }, "missing or premature skill state"));
        if (before is { Enabled: true, Offered: true, Activated: not true })
        {
            trial.Review.SkillSession = d.Id;
            mark = trial.Mark;
            await trial.Prompt(d.Selection.PromptAsync("Activate the actual bundled conductor skill now using disclose_context with id skill::conductor. " +
                "Then stop. This is an isolated test. No onboarding, policy reads or writes, shell, messages or other tools.", ct));
            await trial.Settle(mark, events => Ended(events, d.Id));
            var rows = await client.GetKiroRosterAsync(trial.Workspace, ct);
            trial.Check("Conductor skill disclosure and activation", () => Require(trial.Review.SkillSession == null &&
                trial.Monitor.GetConductorState(d.Id).Activated == true && rows.GetValueOrDefault(d.Id)?.ConductorActivated == true,
                "no matching disclosure plus activation report"));
            trial.Review.SkillSession = null;
        }
        await d.Session.CloseAsync(ct);
    }

    static async Task Link(AcpClient client, Trial trial, string parent, string child, bool enable)
    {
        var mark = trial.Mark;
        var action = enable ? KiroRelationshipAction.Enable : KiroRelationshipAction.Disable;
        Require(await client.RecordKiroRelationshipAsync(parent, child, action, trial.Token) is KiroRelationshipRecorded,
            "unconfirmed relationship operation");
        await trial.Settle(mark);
    }

    static async Task Graph(AcpClient client, Trial trial, Team team, bool ab, bool bc)
    {
        var rows = await client.GetKiroRosterAsync(trial.Workspace, trial.Token);
        void Parent(string id, string? parent)
        {
            Require(rows.ContainsKey(id), $"expected roster entry missing from {rows.Count} rows");
            Require(rows[id].Relationships is { } links && links.ParentSessionId == parent, "missing or incorrect relationship projection");
        }
        Parent(team.A, null);
        Parent(team.B, ab ? team.A : null);
        Parent(team.C, bc ? team.B : null);
    }

    static async Task<bool> Restore(AcpClient client, Trial trial, Team team)
    {
        var ct = trial.Token;
        await Graph(client, trial, team, true, true);
        var mark = trial.Mark;
        var history = new List<KiroPeerMessage>();
        var sessions = new List<AcpSession>();
        foreach (var id in new[] { team.C, team.B, team.A })
        {
            var session = await client.LoadSessionAsync(id, trial.Workspace, update =>
            {
                if (KiroPeerMessage.FromTranscript(update) is { } message) history.Add(message);
            }, ct);
            sessions.Add(session);
            await session.ConfirmKiroModelAsync(Model, Effort, ct);
            trial.Check("saved session selectors", () => Require(session.GetKiroSessionTools() is
                { Messaging: true, Conductor: false, Local: false, Cloud: not true } tools && tools.Awareness == (id == team.A),
                "settings changed after reload"));
        }
        trial.Report($"  historical peer chunks={history.Count}");
        team.Messages.CheckReplay(history, await trial.Settle(mark));
        await Graph(client, trial, team, true, true);
        trial.Begin("unlink and verify remaining graph");
        await Link(client, trial, team.B, team.C, false);
        await Graph(client, trial, team, true, false);
        await Link(client, trial, team.A, team.B, false);
        await Graph(client, trial, team, false, false);
        trial.Begin("close restored sessions");
        foreach (var session in sessions) await session.CloseAsync(ct);
        return true;
    }
}
