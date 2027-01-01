using System.Text.Json;
using Acp.Protocol;

namespace Acp.Tests;

public class CoreSessionLifecycleTests
{
    const string Capabilities = """{"loadSession":true,"sessionCapabilities":{"resume":{},"delete":{},"close":{}}}""";
    const string Flag = """[{"type":"boolean","name":"Flag","id":"flag","currentValue":true}]""";
    static string Cwd => Environment.CurrentDirectory;

    static async Task<AcpClient> ConnectAsync(ScriptedAgent peer, List<AcpEvent> events, string capabilities = Capabilities)
    {
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, new() { OnEvent = events.Add }, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"), $$"""{"protocolVersion":1,"agentCapabilities":{{capabilities}}}""");
        return await connecting;
    }

    static Task RejectAsync(ScriptedAgent peer, JsonElement request) => peer.SendAsync($$$$"""
        {"jsonrpc":"2.0","id":{{{{request.GetProperty("id")}}}},"error":{"code":-32001,"message":"busy","data":{"reason":"locked"}}}
        """);

    [Test]
    [Arguments("""{"loadSession":true,"sessionCapabilities":{"list":{},"close":{}},"_meta":{"delete":{},"resume":{}}}""")]
    [Arguments("""{"sessionCapabilities":{"delete":null,"resume":true}}""")]
    [Arguments("""{"sessionCapabilities":{"delete":true,"resume":[]}}""")]
    public async Task Only_explicit_object_capabilities_enable_delete_and_resume(string capabilities)
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer, [], capabilities);
        await Assert.That(async () => await client.DeleteSessionAsync("s", peer.Deadline)).Throws<NotSupportedException>();
        await Assert.That(async () => await client.ResumeSessionAsync("s", Cwd, peer.Deadline)).Throws<NotSupportedException>();
        await peer.OpenAsync(client); // first write after initialize
    }

    [Test]
    public async Task Invalid_input_and_pre_dispatch_cancellation_do_not_claim_a_slot_or_send()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer, []);
        await Assert.That(async () => await client.DeleteSessionAsync(" ", peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.ResumeSessionAsync("", Cwd, peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.ResumeSessionAsync("s", "relative", peer.Deadline)).Throws<ArgumentException>();
        var cancelled = new CancellationToken(canceled: true);
        await Assert.That(async () => await client.DeleteSessionAsync("s", cancelled)).Throws<OperationCanceledException>();
        await Assert.That(async () => await client.ResumeSessionAsync("s", Cwd, cancelled)).Throws<OperationCanceledException>();
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Resume_uses_the_requested_ID_and_stages_config_without_mixing_in_concurrent_load_replay()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using var client = await ConnectAsync(peer, events);
        var history = new List<SessionNotification>();
        var loading = client.LoadSessionAsync("other", Cwd, history.Add, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        var resuming = client.ResumeSessionAsync("saved", Cwd, peer.Deadline);
        var resume = await peer.ReceiveAsync("session/resume");
        var args = resume.GetProperty("params");
        await Assert.That(args.GetProperty("sessionId").GetString()).IsEqualTo("saved");
        await Assert.That(args.GetProperty("cwd").GetString()).IsEqualTo(Cwd);
        await Assert.That(args.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(async () => await client.DeleteSessionAsync("saved", peer.Deadline)).Throws<InvalidOperationException>();
        await Assert.That(async () => await client.ResumeSessionAsync("other", Cwd, peer.Deadline)).Throws<InvalidOperationException>();
        await peer.AnnounceAsync("saved", Flag);
        await peer.AnnounceAsync("other", "[]");
        await peer.ReplyAsync(resume, """{"sessionId":"unexpected","_meta":{"source":"stored"}}""");
        var session = await resuming;
        await peer.ReplyAsync(load, "{}");
        await loading;
        await Assert.That(history is [{ SessionId: "other" }]).IsTrue();
        await Assert.That(events is [SessionUpdateReceived { Scope: UpdateScope.DuringResume },
            SessionUpdateReceived { Scope: UpdateScope.DuringLoad },
            SessionOpened { SessionId: "saved", Initial: ResumeSessionResponse, ConfigOptions: [SessionConfigBoolean] },
            SessionOpened { Initial: LoadSessionResponse }]).IsTrue();
        await Assert.That(session.Id).IsEqualTo("saved");
        await Assert.That(session.ConfigOptions is [SessionConfigBoolean { CurrentValue: true }]).IsTrue();
        if (session.Initial is not ResumeSessionResponse response) throw new InvalidDataException();
        await Assert.That(response.Extra!["sessionId"].GetString()).IsEqualTo("unexpected");
        await Assert.That(response.Meta!.Value.GetProperty("source").GetString()).IsEqualTo("stored");
    }

    [Test]
    public async Task Failed_resume_does_not_publish_early_config_or_replace_an_open_registration()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using var client = await ConnectAsync(peer, events);
        var session = await peer.OpenAsync(client);
        var resuming = client.ResumeSessionAsync(session.Id, Cwd, peer.Deadline);
        var resume = await peer.ReceiveAsync("session/resume");
        await Assert.That(async () => await session.CloseAsync(peer.Deadline)).Throws<InvalidOperationException>();
        await peer.AnnounceAsync(session.Id, Flag);
        await RejectAsync(peer, resume);
        await Assert.That(async () => await resuming).Throws<AcpException>();
        await Assert.That(session.ConfigOptions).IsEmpty();
        await Assert.That(events is [SessionOpened, SessionUpdateReceived]).IsTrue();
        var change = session.SetConfigOptionAsync("flag", true, peer.Deadline);
        var set = await peer.ReceiveAsync("session/set_config_option");
        await Assert.That(async () => await client.ResumeSessionAsync(session.Id, Cwd, peer.Deadline)).Throws<InvalidOperationException>();
        await peer.ReplyAsync(set, """{"configOptions":[]}""");
        await change;
    }

    [Test]
    public async Task Delete_requires_explicit_close_and_a_successful_reply_is_distinct_from_close_and_ID_reuse()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using var client = await ConnectAsync(peer, events, """{"sessionCapabilities":{"resume":{},"delete":{},"close":{}}}""");
        var original = await peer.OpenAsync(client);
        var resuming = client.ResumeSessionAsync("s", Cwd, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/resume"), $$"""{"configOptions":{{Flag}}}""");
        var alias = await resuming;
        await Assert.That(original.ConfigOptions is [SessionConfigBoolean]).IsTrue();
        await Assert.That(async () => await client.DeleteSessionAsync("s", peer.Deadline)).Throws<InvalidOperationException>();
        var closing = alias.CloseAsync(peer.Deadline);
        var close = await peer.ReceiveAsync("session/close");
        await Assert.That(async () => await client.DeleteSessionAsync("s", peer.Deadline)).Throws<InvalidOperationException>();
        await peer.ReplyAsync(close, "{}");
        await closing;
        await Assert.That(original.IsClosed && alias.IsClosed).IsTrue();
        var deleting = client.DeleteSessionAsync("s", peer.Deadline);
        var delete = await peer.ReceiveAsync("session/delete");
        await Assert.That(delete.GetProperty("params").GetRawText()).IsEqualTo("""{"sessionId":"s"}""");
        await Assert.That(events is [SessionOpened, SessionOpened, SessionClosed]).IsTrue();
        await peer.ReplyAsync(delete, """{"_meta":{"detail":1},"future":2}""");
        var result = await deleting;
        await Assert.That(result.Meta!.Value.GetProperty("detail").GetInt32()).IsEqualTo(1);
        await Assert.That(result.Extra!["future"].GetInt32()).IsEqualTo(2);
        var fresh = await peer.OpenAsync(client);
        await Assert.That(events is [SessionOpened, SessionOpened, SessionClosed, SessionDeleted { SessionId: "s" }, SessionOpened]).IsTrue();
        await Assert.That(async () => await original.CloseAsync(peer.Deadline)).Throws<ObjectDisposedException>();
        await Assert.That(fresh.IsClosed).IsFalse();
        await Assert.That(fresh.ConfigOptions).IsEmpty();
    }

    [Test]
    public async Task Deletion_reserves_only_its_ID_and_an_error_releases_it_without_acknowledgment()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using var client = await ConnectAsync(peer, events);
        var deleting = client.DeleteSessionAsync("a", peer.Deadline);
        var delete = await peer.ReceiveAsync("session/delete");
        await Assert.That(async () => await client.DeleteSessionAsync("a", peer.Deadline)).Throws<InvalidOperationException>();
        await Assert.That(async () => await client.LoadSessionAsync("a", Cwd, peer.Deadline)).Throws<InvalidOperationException>();
        await Assert.That(async () => await client.ResumeSessionAsync("a", Cwd, peer.Deadline)).Throws<InvalidOperationException>();
        await peer.OpenAsync(client, "b");
        await RejectAsync(peer, delete);
        var error = await Assert.That(async () => await deleting).Throws<AcpException>();
        await Assert.That(error!.Code).IsEqualTo(-32001);
        await Assert.That(error.ErrorData.GetProperty("reason").GetString()).IsEqualTo("locked");
        var loading = client.LoadSessionAsync("a", Cwd, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/load"), "{}");
        await loading;
        await Assert.That(events is [SessionOpened { SessionId: "b" }, SessionOpened { SessionId: "a" }]).IsTrue();
    }

    [Test]
    public async Task A_new_ID_colliding_with_a_pending_delete_fails_the_connection_instead_of_opening_it()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using (var client = await ConnectAsync(peer, events))
        {
            var deleting = client.DeleteSessionAsync("s", peer.Deadline);
            await peer.ReceiveAsync("session/delete");
            await Assert.That(async () => await peer.OpenAsync(client)).Throws<InvalidDataException>();
            await Assert.That(async () => await deleting).Throws<InvalidDataException>();
        }
        await Assert.That(events is [ConnectionEnded { Error: InvalidDataException }]).IsTrue();
    }

    [Test]
    [Arguments("null")]
    [Arguments("""{"tag":1,"tag":2}""")]
    public async Task Missing_or_ambiguous_result_is_not_a_delete_acknowledgment(string result)
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using (var client = await ConnectAsync(peer, events))
        {
            var deleting = client.DeleteSessionAsync("s", peer.Deadline);
            await peer.ReplyAsync(await peer.ReceiveAsync("session/delete"), result);
            await Assert.That(async () => await deleting).Throws<JsonException>();
        }
        await Assert.That(events is [ConnectionEnded { Error: JsonException }]).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Dispatched_cancellation_ends_the_connection_without_acknowledgment_or_open(bool delete)
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using (var client = await ConnectAsync(peer, events))
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
            Task pending = delete ? client.DeleteSessionAsync("s", cancel.Token) : client.ResumeSessionAsync("s", Cwd, cancel.Token);
            await peer.ReceiveAsync(delete ? "session/delete" : "session/resume");
            await cancel.CancelAsync();
            await Assert.That(async () => await pending).Throws<OperationCanceledException>();
            await Assert.That(async () => await client.LoadSessionAsync("s", Cwd, peer.Deadline)).Throws<IOException>();
        }
        await Assert.That(events is [ConnectionEnded { Error: OperationCanceledException }]).IsTrue();
    }
}
