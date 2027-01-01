using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class WorkflowSetupTests
{
    const string Create = """{"parentSessionId":"p","workflowPath":"recipe","inputs":{}}""";
    const string Workflow = """{"workflowId":"w"}""";
    const string State = """{"workflowId":"w","parentSessionId":"p","workflowName":"check","status":"running","root":{"nodeId":"root","type":"sequence","status":"pending"}}""";
    const string Created = "{\"workflowId\":\"w\",\"initialState\":" + State + "}";
    const string Loaded = "{\"workflowId\":\"w\",\"state\":" + State + ",\"stepSessions\":[]}";
    const string Step = """{"nodeId":"n","nodePath":["root","n"],"sessionId":"worker","extra":2}""";

    static async Task<AcpClient> ConnectAsync(ScriptedAgent peer, AcpClientOptions? options = null,
        string methods = """["_kiro/workflow/new","_kiro/workflow/load","_kiro/workflow/inspect","_kiro/workflow/invoke","_kiro/workflow/pause","_kiro/workflow/resume"]""")
    {
        var client = AcpClient.ConnectAsync(peer.Input, peer.Output, options, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"_meta":{"kiro":{"extensionMethods":METHODS}}}}""".Replace("METHODS", methods));
        return await client;
    }

    static async Task ReplyAsync(ScriptedAgent peer, string action, string expected, string result)
    {
        var frame = await peer.ReceiveAsync("_kiro/workflow/" + action);
        await Assert.That(JsonElement.DeepEquals(frame.GetProperty("params"), JsonElement.Parse(expected))).IsTrue();
        await peer.ReplyAsync(frame, result);
    }

    [Test]
    public async Task Creation_does_not_invoke_and_only_explicit_load_returns_step_sessions()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var creating = client.CreateKiroWorkflowAsync(new("p", "recipe"), peer.Deadline);
        await ReplyAsync(peer, "new", Create, Created);
        var created = await creating;
        await Assert.That(created is { InitialState: { ParentSessionId: "p", Status: "running" }, Root.Status: "pending", Warnings: null }).IsTrue();
        var id = created.InitialState.WorkflowId;
        var inspecting = client.InspectKiroWorkflowAsync(id, peer.Deadline);
        await ReplyAsync(peer, "inspect", Workflow, Created.Replace("initialState", "state"));
        await Assert.That((await inspecting).Root.Status).IsEqualTo("pending");
        var conflicting = client.InspectKiroWorkflowAsync(id, peer.Deadline);
        await ReplyAsync(peer, "inspect", Workflow, Loaded.Replace("\"state\"", "\"parentSessionId\":\"other\",\"state\""));
        await Assert.That(async () => await conflicting).Throws<InvalidDataException>();
        var loading = client.LoadKiroWorkflowAsync(id, peer.Deadline);
        await ReplyAsync(peer, "load", Workflow, Loaded);
        await Assert.That(await loading is { State.WorkflowId: "w", StepSessions: [] }).IsTrue();
        await peer.OpenAsync(client, "barrier");
    }

    [Test]
    public async Task Explicit_invocation_pause_load_and_resume_keep_parent_and_step_observations_distinct()
    {
        await using var peer = new ScriptedAgent();
        var reports = new List<KiroWorkflowNotification?>();
        await using var client = await ConnectAsync(peer, new()
        {
            OnEvent = item => { if (item is ExtensionNotification note) reports.Add(note.GetKiroWorkflowNotification()); }
        });
        var creating = client.CreateKiroWorkflowAsync(new("p", "recipe", new Dictionary<string, string> { ["topic"] = "a & b" },
            ["workspace"], "review"), peer.Deadline);
        await ReplyAsync(peer, "new",
            """{"workflowPath":"recipe","parentSessionId":"p","inputs":{"topic":"a & b"},"workspacePaths":["workspace"],"runLabel":"review"}""",
            Created.Replace("\"initialState\"", "\"warnings\":[\"check input\"],\"future\":1,\"initialState\""));
        var created = await creating;
        await Assert.That(created.Warnings is ["check input"]).IsTrue();
        await Assert.That(created.Result.GetProperty("future").GetInt32()).IsEqualTo(1);
        var id = created.InitialState.WorkflowId;
        var invoking = client.InvokeKiroWorkflowAsync(id, peer.Deadline);
        await ReplyAsync(peer, "invoke", Workflow, """{"workflowId":"w","status":"running"}""");
        await invoking;
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/workflow/node_start","params":{"parentSessionId":"p","workflowId":"w","nodeId":"n","type":"step","sessionId":"worker"}}""");
        const string user = """{"workflowId":"w","initiator":"user","reason":"review"}""";
        var pausing = client.PauseKiroWorkflowAsync(id, "review", peer.Deadline);
        await ReplyAsync(peer, "pause", user, """{"paused":true}""");
        await pausing;
        var loading = client.LoadKiroWorkflowAsync(id, peer.Deadline);
        await ReplyAsync(peer, "load", Workflow,
            """{"workflowId":"w","state":{"workflowId":"w","parentSessionId":"p","workflowName":"check","status":"paused","root":{"nodeId":"root","type":"sequence","status":"paused","children":[{"nodeId":"n","type":"step","status":"paused","sessionId":"worker"}]}},"nodePlan":[],"stepSessions":[""" + Step + "]}");
        var loaded = await loading;
        await Assert.That(loaded is { State.ParentSessionId: "p", Root.Children: [{ WorkerSessionId: "worker" }],
            StepSessions: [{ NodeId: "n", NodePath: ["root", "n"], SessionId: "worker" }] }).IsTrue();
        await Assert.That(loaded.StepSessions[0].Fields.GetProperty("extra").GetInt32()).IsEqualTo(2);
        await Assert.That(loaded.Result.GetProperty("nodePlan").GetArrayLength()).IsEqualTo(0);
        var resuming = client.ResumeKiroWorkflowAsync(id, "review", peer.Deadline);
        await ReplyAsync(peer, "resume", user, """{"workflowId":"w","status":"running"}""");
        await resuming;
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/workflow/run_complete","params":{"parentSessionId":"p","workflowId":"w","status":"completed"}}""");
        await peer.OpenAsync(client, "barrier");
        await Assert.That(reports is [KiroWorkflowNodeStarted { ParentSessionId: "p", WorkflowId: "w", WorkerSessionId: "worker" },
            KiroWorkflowRunCompleted { ParentSessionId: "p", WorkflowId: "w", Status: "completed" }]).IsTrue();
    }

    [Test]
    public async Task Missing_or_conflicting_creation_identity_and_malformed_advisories_do_not_confirm_creation()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        foreach (var result in new[]
        {
            Created.Replace("initialState", "state"), Created.Replace("\"workflowId\":\"w\",\"initialState\"", "\"initialState\""),
            Created.Replace(State, State.Replace("\"w\"", "\"other\"")), Created.Replace("parentSessionId", "sessionId"),
            Created.Replace("\"p\"", "\"other\""), Created.Replace("\"initialState\"", "\"parentSessionId\":null,\"initialState\""),
            Created.Replace("\"initialState\"", "\"warnings\":[\"one\",null],\"initialState\"")
        })
        {
            var creating = client.CreateKiroWorkflowAsync(new("p", "recipe"), peer.Deadline);
            await ReplyAsync(peer, "new", Create, result);
            await Assert.That(async () => await creating).Throws<InvalidDataException>();
        }
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Load_requires_both_workflow_ids_parent_and_complete_step_rows()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        foreach (var result in new[]
        {
            Loaded.Replace("\"w\"", "\"other\""), Loaded.Replace(State, State.Replace("workflowId", "other")),
            Loaded.Replace("parentSessionId", "sessionId"), Loaded.Replace("\"state\"", "\"parentSessionId\":\"other\",\"state\""),
            Loaded.Replace("stepSessions", "steps"), Loaded.Replace("[]", "[" + Step + ",{}]"),
            Loaded.Replace("[]", "[" + Step.Replace("worker", " ") + "]"),
            Loaded.Replace("[]", "[" + Step.Replace("\"root\",\"n\"", "\"other\"") + "]"),
            Loaded.Replace("[]", "[" + Step.Replace("\"extra\"", "\"workflowId\"") + "]"),
            Loaded.Replace("[]", "[" + Step.Replace("\"extra\":2", "\"parentSessionId\":\"foreign\"") + "]")
        })
        {
            var loading = client.LoadKiroWorkflowAsync("w", peer.Deadline);
            await ReplyAsync(peer, "load", Workflow, result);
            await Assert.That(async () => await loading).Throws<InvalidDataException>();
        }
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Setup_propagates_structured_errors_without_fallback_or_cleanup()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var creating = client.CreateKiroWorkflowAsync(new("p", "recipe"), peer.Deadline);
        var id = (await peer.ReceiveAsync("_kiro/workflow/new")).GetProperty("id").GetInt64();
        await peer.SendAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32000,"message":"busy","data":{"errorType":"SessionHeldElsewhereError"}}}""");
        await Assert.That(async () => await creating).Throws<AcpException>();
        await Assert.That(creating.Exception?.InnerException is AcpException { Code: -32000 } held &&
            held.ErrorData.GetProperty("errorType").GetString() == "SessionHeldElsewhereError").IsTrue();
        var loading = client.LoadKiroWorkflowAsync("w", peer.Deadline);
        id = (await peer.ReceiveAsync("_kiro/workflow/load")).GetProperty("id").GetInt64();
        await peer.SendAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32603,"message":"missing","data":{"errorType":"WorkflowNotFoundError"}}}""");
        await Assert.That(async () => await loading).Throws<AcpException>();
        await Assert.That(loading.Exception?.InnerException is AcpException { Code: -32603 } missing &&
            missing.ErrorData.GetProperty("errorType").GetString() == "WorkflowNotFoundError").IsTrue();
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Only_exact_setup_methods_allow_dispatch()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer, methods: """["_kiro/workflow/create","_kiro/workflow/New","_kiro/workflow/inspect","_kiro/workflow/loadAll"]""");
        await Assert.That(async () => await client.CreateKiroWorkflowAsync(new("p", "recipe"), peer.Deadline)).Throws<NotSupportedException>();
        await Assert.That(async () => await client.LoadKiroWorkflowAsync("w", peer.Deadline)).Throws<NotSupportedException>();
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Bad_arguments_and_pre_cancelled_setup_do_not_dispatch()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        foreach (var request in new KiroWorkflowCreateRequest[]
        {
            new(" ", "recipe"), new("p", ""), new("p", "recipe", WorkspacePaths: [" "]), new("p", "recipe", RunLabel: " ")
        })
            await Assert.That(async () => await client.CreateKiroWorkflowAsync(request, peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.LoadKiroWorkflowAsync(" ", peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.CreateKiroWorkflowAsync(new("p", "recipe"), new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(async () => await client.LoadKiroWorkflowAsync("w", new CancellationToken(true))).Throws<OperationCanceledException>();
        await peer.OpenAsync(client);
    }
}
