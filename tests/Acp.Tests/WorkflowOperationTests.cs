using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class WorkflowOperationTests
{
    const string AllMethods = """
        ["_kiro/workflow/list","_kiro/workflow/listRecipes","_kiro/workflow/inspect","_kiro/workflow/invoke",
         "_kiro/workflow/pause","_kiro/workflow/resume","_kiro/workflow/cancel","_kiro/workflow/retry"]
        """;
    const string Session = """{"sessionId":"s"}""";
    const string Workflow = """{"workflowId":"w"}""";
    const string Node = """{"workflowId":"w","nodeId":"n"}""";
    const string UserRequest = """{"workflowId":"w","initiator":"user","reason":"review"}""";
    const string Inspection = """{"workflowId":"w","state":{"workflowId":"w","parentSessionId":"s","workflowName":"check","status":"paused","root":{"nodeId":"root","type":"sequence","status":"paused","children":[{"nodeId":"n","type":"step","status":"paused","sessionId":"worker"}]}},"nodePlan":[],"future":7}""";

    static async Task<AcpClient> ConnectAsync(ScriptedAgent peer, string methods = AllMethods)
    {
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, cancellationToken: peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"_meta":{"kiro":{"extensionMethods":METHODS}}}}"""
                .Replace("METHODS", methods.ReplaceLineEndings("")));
        return await connecting;
    }

    static async Task ReplyAsync(ScriptedAgent peer, string action, string expected, string reply)
    {
        var request = await peer.ReceiveAsync("_kiro/workflow/" + action);
        await Assert.That(JsonElement.DeepEquals(request.GetProperty("params"), JsonElement.Parse(expected))).IsTrue();
        await peer.ReplyAsync(request, reply);
    }

    [Test]
    public async Task Exact_advertisements_are_required_even_with_a_workflow_launch_selector()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer, """["_kiro/workflow/","_kiro/workflow/List","_kiro/workflow/resumeAll"]""");
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/new"),
            """{"sessionId":"s","configOptions":[{"id":"workflowLaunch","name":"Launch","type":"select","currentValue":"when-asked","options":[{"name":"Ask","value":"when-asked"}]}]}""");
        await opening;
        foreach (var call in new Func<Task>[]
        {
            () => client.ListKiroWorkflowsAsync("s", peer.Deadline),
            () => client.ListKiroWorkflowRecipesAsync("s", peer.Deadline),
            () => client.InspectKiroWorkflowAsync("w", peer.Deadline),
            () => client.InvokeKiroWorkflowAsync("w", peer.Deadline),
            () => client.PauseKiroWorkflowAsync("w", "review", peer.Deadline),
            () => client.ResumeKiroWorkflowAsync("w", "review", peer.Deadline),
            () => client.CancelKiroWorkflowAsync("w", "review", peer.Deadline),
            () => client.RetryKiroWorkflowNodeAsync("w", "n", peer.Deadline)
        })
            await Assert.That(call).Throws<NotSupportedException>();
        await peer.OpenAsync(client, "barrier");
    }

    [Test]
    public async Task List_and_recipe_discovery_preserve_rows_unknown_fields_and_empty_catalogs()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var listing = client.ListKiroWorkflowsAsync("s", peer.Deadline);
        await ReplyAsync(peer, "list", Session,
            """{"runs":[{"workflowId":"w","parentSessionId":"s","name":"label","workflowName":"check","status":"future"}],"extra":1}""");
        var list = await listing;
        await Assert.That(list.Runs is [{ WorkflowId: "w", ParentSessionId: "s", WorkflowName: "check", Status: "future" }]).IsTrue();
        await Assert.That(list.Result.GetProperty("extra").GetInt32()).IsEqualTo(1);
        var discovery = client.ListKiroWorkflowRecipesAsync("s", peer.Deadline);
        await ReplyAsync(peer, "listRecipes", Session,
            """{"recipes":[{"name":"check","source":"builtin","builtIn":true,"description":"Example","plan":[]},{"name":"draft","source":"local","builtIn":false,"validationError":"invalid"}]}""");
        var catalog = await discovery;
        await Assert.That(catalog.Recipes is [{ Name: "check", BuiltIn: true, Description: "Example" },
            { BuiltIn: false, ValidationError: "invalid" }]).IsTrue();
        await Assert.That(catalog.Recipes[0].Fields.GetProperty("plan").GetArrayLength()).IsEqualTo(0);
        var empty = client.ListKiroWorkflowsAsync("s", peer.Deadline);
        await ReplyAsync(peer, "list", Session, """{"runs":[]}""");
        await Assert.That((await empty).Runs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Inspection_distinguishes_worker_state_from_parent_and_checks_both_echoes()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var reading = client.InspectKiroWorkflowAsync("w", peer.Deadline);
        await ReplyAsync(peer, "inspect", Workflow, Inspection);
        var inspection = await reading;
        await Assert.That(inspection is { State: { WorkflowId: "w", ParentSessionId: "s", Status: "paused" },
            Root: { WorkerSessionId: null, Children: [{ NodeId: "n", WorkerSessionId: "worker" }] } }).IsTrue();
        await Assert.That(inspection.Result.GetProperty("future").GetInt32()).IsEqualTo(7);
        foreach (var invalid in new[]
        {
            Inspection.Replace("\"w\",\"state\"", "\"other\",\"state\""),
            Inspection.Replace("\"w\",\"parentSessionId\"", "\"other\",\"parentSessionId\""),
            Inspection.Replace("\"nodeId\":\"n\"", "\"nodeId\":null")
        })
        {
            var invalidState = client.InspectKiroWorkflowAsync("w", peer.Deadline);
            await ReplyAsync(peer, "inspect", Workflow, invalid);
            await Assert.That(async () => await invalidState).Throws<InvalidDataException>();
        }
    }

    [Test]
    public async Task Malformed_replies_never_become_empty_or_partial_results()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var listing = client.ListKiroWorkflowsAsync("s", peer.Deadline);
        await ReplyAsync(peer, "list", Session, "{}");
        await Assert.That(async () => await listing).Throws<InvalidDataException>();
        var discovery = client.ListKiroWorkflowRecipesAsync("s", peer.Deadline);
        await ReplyAsync(peer, "listRecipes", Session, """{"recipes":[{"name":"a","source":"local","builtIn":false},null]}""");
        await Assert.That(async () => await discovery).Throws<InvalidDataException>();
    }

    [Test]
    public async Task Controls_send_only_the_explicit_request_and_report_immediate_results()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var invoke = client.InvokeKiroWorkflowAsync("w", peer.Deadline);
        await ReplyAsync(peer, "invoke", Workflow, """{"workflowId":"w","status":"running"}""");
        await Assert.That(await invoke is { WorkflowId: "w", Status: "running" }).IsTrue();
        var pause = client.PauseKiroWorkflowAsync("w", "review", peer.Deadline);
        await ReplyAsync(peer, "pause", UserRequest, """{"paused":true}""");
        await Assert.That((await pause).Paused).IsTrue();
        var resume = client.ResumeKiroWorkflowAsync("w", "review", peer.Deadline);
        await ReplyAsync(peer, "resume", UserRequest, """{"workflowId":"w","status":"future"}""");
        await Assert.That((await resume).Status).IsEqualTo("future");
        var retry = client.RetryKiroWorkflowNodeAsync("w", "n", peer.Deadline);
        await ReplyAsync(peer, "retry", Node, """{"workflowId":"w","status":"running","retriedNodeIds":["n"]}""");
        await Assert.That(await retry is { RetriedNodeIds: ["n"] }).IsTrue();
        var cancel = client.CancelKiroWorkflowAsync("w", "review", peer.Deadline);
        await ReplyAsync(peer, "cancel", UserRequest, """{"ok":true,"previousStatus":"paused"}""");
        await Assert.That(await cancel is { Ok: true, PreviousStatus: "paused" }).IsTrue();
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Optional_identity_echoes_cannot_redirect_a_query_or_confirm_a_different_mutation()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var list = client.ListKiroWorkflowsAsync("s", peer.Deadline);
        await ReplyAsync(peer, "list", Session, """{"sessionId":"other","runs":[]}""");
        await Assert.That(async () => await list).Throws<InvalidDataException>();
        var recipes = client.ListKiroWorkflowRecipesAsync("s", peer.Deadline);
        await ReplyAsync(peer, "listRecipes", Session, """{"sessionId":null,"recipes":[]}""");
        await Assert.That(async () => await recipes).Throws<InvalidDataException>();
        var pause = client.PauseKiroWorkflowAsync("w", "review", peer.Deadline);
        await ReplyAsync(peer, "pause", UserRequest, """{"workflowId":"other","paused":true}""");
        await Assert.That(async () => await pause).Throws<InvalidDataException>();
        var cancel = client.CancelKiroWorkflowAsync("w", "review", peer.Deadline);
        await ReplyAsync(peer, "cancel", UserRequest, """{"workflowId":3,"ok":true,"previousStatus":"running"}""");
        await Assert.That(async () => await cancel).Throws<InvalidDataException>();
        await peer.OpenAsync(client, "barrier");
    }

    [Test]
    public async Task Mismatches_and_structured_errors_do_not_trigger_retries_or_cleanup()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var invoke = client.InvokeKiroWorkflowAsync("w", peer.Deadline);
        await ReplyAsync(peer, "invoke", Workflow, """{"workflowId":"other","status":"running"}""");
        await Assert.That(async () => await invoke).Throws<InvalidDataException>();
        var retry = client.RetryKiroWorkflowNodeAsync("w", "n", peer.Deadline);
        await ReplyAsync(peer, "retry", Node, """{"workflowId":"w","status":"running","retriedNodeIds":["other"]}""");
        await Assert.That(async () => await retry).Throws<InvalidDataException>();
        var pause = client.PauseKiroWorkflowAsync("w", "review", peer.Deadline);
        await ReplyAsync(peer, "pause", UserRequest, """{"paused":"true"}""");
        await Assert.That(async () => await pause).Throws<InvalidDataException>();
        var cancel = client.CancelKiroWorkflowAsync("w", "review", peer.Deadline);
        var id = (await peer.ReceiveAsync("_kiro/workflow/cancel")).GetProperty("id").GetInt64();
        await peer.SendAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32000,"message":"busy","data":{"errorType":"SessionHeldElsewhereError"}}}""");
        await Assert.That(async () => await cancel).Throws<AcpException>();
        await Assert.That(cancel.Exception?.InnerException is AcpException { Code: -32000 } error &&
            error.ErrorData.GetProperty("errorType").GetString() == "SessionHeldElsewhereError").IsTrue();
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Cancellation_after_dispatch_closes_the_connection_without_a_workflow_result()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
        var invoke = client.InvokeKiroWorkflowAsync("w", stop.Token);
        await peer.ReceiveAsync("_kiro/workflow/invoke");
        await stop.CancelAsync();
        await Assert.That(async () => await invoke).Throws<OperationCanceledException>();
        await Assert.That(async () => await client.InspectKiroWorkflowAsync("w", peer.Deadline)).Throws<IOException>();
    }

    [Test]
    public async Task Blank_identifiers_reasons_and_pre_cancelled_calls_do_not_dispatch()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        await Assert.That(async () => await client.ListKiroWorkflowsAsync(" ", peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.InvokeKiroWorkflowAsync("", peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.ResumeKiroWorkflowAsync("w", " ", peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.RetryKiroWorkflowNodeAsync("w", "", peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.InvokeKiroWorkflowAsync("w", new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await peer.OpenAsync(client);
    }
}
