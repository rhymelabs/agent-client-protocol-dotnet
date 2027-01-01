using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class ForkSessionTests
{
    static string Cwd => Environment.CurrentDirectory;
    static async Task<AcpClient> ConnectAsync(ScriptedAgent peer, List<AcpEvent> events, string fork = "{}")
    {
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, new() { OnEvent = events.Add }, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"fork":FORK,"close":{},"delete":{}}}}""".Replace("FORK", fork));
        return await connecting;
    }

    [Test]
    public async Task Fork_reports_a_saved_id_not_an_open_handle_or_a_replacement_catalog()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using var client = await ConnectAsync(peer, events);
        var parent = await peer.OpenAsync(client, "parent");
        var fork = parent.ForkAsync(Cwd, peer.Deadline);
        var request = await peer.ReceiveAsync("session/fork");
        var args = request.GetProperty("params");
        await Assert.That(args.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(args.GetProperty("sessionId").GetString()).IsEqualTo(parent.Id);
        await Assert.That(args.GetProperty("cwd").GetString()).IsEqualTo(Cwd);
        await Assert.That(async () => await parent.CloseAsync(peer.Deadline)).Throws<InvalidOperationException>();
        await peer.OpenAsync(client, "other");
        await peer.ReplyAsync(request, """{"sessionId":"child","configOptions":[{"id":"flag","type":"boolean","name":"Flag","currentValue":true}],"modes":{"future":1},"_meta":{"trace":"x"},"future":2}""");
        var result = await fork;
        await Assert.That(result.ConfigOptions is [SessionConfigBoolean { CurrentValue: true }]).IsTrue();
        await Assert.That(result.Modes!.Value.GetProperty("future").GetInt32()).IsEqualTo(1);
        await Assert.That(result.Meta!.Value.GetProperty("trace").GetString()).IsEqualTo("x");
        await Assert.That(result.Extra!["future"].GetInt32()).IsEqualTo(2);
        await Assert.That(parent.ConfigOptions).IsEmpty();
        await Assert.That(events is [SessionOpened, SessionOpened, SessionForked { SourceSessionId: "parent", Response.SessionId: "child" }]).IsTrue();
        var load = client.LoadSessionAsync(result.SessionId, Cwd, peer.Deadline);
        var loading = await peer.ReceiveAsync("session/load");
        await Assert.That(loading.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("child");
        await peer.ReplyAsync(loading, "{}");
        var child = await load;
        await Assert.That(child.ConfigOptions).IsEmpty();
        var close = child.CloseAsync(peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/close"), "{}");
        await close;
        await Assert.That(parent.IsClosed).IsFalse();
    }

    [Test]
    public async Task Fork_snapshot_is_not_a_live_mode_change_on_either_session()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output,
            new() { OnEvent = new KiroSessionMonitor(events.Add).Observe }, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"fork":{}}}}""");
        await using var client = await connecting;
        var parent = await peer.OpenAsync(client, "parent");
        var fork = parent.ForkAsync(Cwd, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/fork"),
            """{"sessionId":"child","modes":{"currentModeId":"x","availableModes":[{"name":"X","id":"x"}]}}""");
        var load = client.LoadSessionAsync((await fork).SessionId, Cwd, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/load"), "{}");
        var child = await load;
        await Assert.That(events is [SessionOpened, SessionForked { SourceSessionId: "parent", Response.SessionId: "child" },
            SessionOpened { SessionId: "child", Modes.CurrentModeId: null }]).IsTrue();
        await Assert.That(async () => await parent.SetModeAsync("x", peer.Deadline)).Throws<NotSupportedException>();
        await Assert.That(async () => await child.SetModeAsync("x", peer.Deadline)).Throws<NotSupportedException>();
        await peer.OpenAsync(client, "fence");
    }

    [Test]
    [Arguments("null")]
    [Arguments("true")]
    [Arguments("[]")]
    public async Task Invalid_fork_capability_sends_nothing(string value)
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer, [], value);
        var parent = await peer.OpenAsync(client);
        await Assert.That(async () => await parent.ForkAsync(Cwd, peer.Deadline)).Throws<NotSupportedException>();
        await peer.OpenAsync(client, "fence");
    }

    [Test]
    public async Task Reject_invalid_or_busy_source_and_never_retry_or_replace_after_refusal()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using var client = await ConnectAsync(peer, events);
        var parent = await peer.OpenAsync(client);
        await Assert.That(async () => await parent.ForkAsync("relative", peer.Deadline)).Throws<ArgumentException>();
        var prompt = parent.PromptAsync("hi", peer.Deadline).SingleAsync().AsTask();
        var request = await peer.ReceiveAsync("session/prompt");
        await Assert.That(async () => await parent.ForkAsync(Cwd, peer.Deadline)).Throws<InvalidOperationException>();
        await peer.ReplyAsync(request, """{"stopReason":"end_turn"}""");
        await prompt;
        var fork = parent.ForkAsync(Cwd, peer.Deadline);
        var id = (await peer.ReceiveAsync("session/fork")).GetProperty("id");
        await peer.SendAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32000,"message":"denied","data":{"reason":"busy"}}}""");
        var error = await Assert.That(async () => await fork).Throws<AcpException>();
        await Assert.That(error!.ErrorData.GetProperty("reason").GetString()).IsEqualTo("busy");
        var close = parent.CloseAsync(peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/close"), "{}");
        await close;
        await peer.OpenAsync(client, parent.Id);
        await Assert.That(async () => await parent.ForkAsync(Cwd, peer.Deadline)).Throws<ObjectDisposedException>();
        await peer.OpenAsync(client, "fence");
        await Assert.That(events.Any(item => item is SessionForked)).IsFalse();
    }

    [Test]
    [Arguments(" ")]
    [Arguments("parent")]
    [Arguments("other")]
    [Arguments("deleting")]
    public async Task Invalid_or_conflicting_fork_identity_is_not_a_success(string id)
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using (var client = await ConnectAsync(peer, events))
        {
            var parent = await peer.OpenAsync(client, "parent");
            await peer.OpenAsync(client, "other");
            var deleting = client.DeleteSessionAsync("deleting", peer.Deadline);
            await peer.ReceiveAsync("session/delete");
            var fork = parent.ForkAsync(Cwd, peer.Deadline);
            await peer.ReplyAsync(await peer.ReceiveAsync("session/fork"), $$"""{"sessionId":"{{id}}"}""");
            await Assert.That(async () => await fork).Throws<InvalidDataException>();
            await Assert.That(async () => await deleting).Throws<InvalidDataException>();
        }
        await Assert.That(events is [SessionOpened, SessionOpened, ConnectionEnded { Error: InvalidDataException }]).IsTrue();
    }
}
