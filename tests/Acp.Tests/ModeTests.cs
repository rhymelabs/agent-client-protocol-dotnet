using System.Text.Json;
using Acp.Protocol;

namespace Acp.Tests;

public class ModeTests
{
    const string Modes = """{"currentModeId":"a","availableModes":[{"id":"a","name":"First"},{"id":"b","name":"Next","description":"Details","extra":9}],"_meta":{"marker":1},"future":true}""";

    static Task UpdateAsync(ScriptedAgent peer, string id, string mode) => peer.SendAsync($$$$"""
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{{id}}}}","update":{"sessionUpdate":"current_mode_update","currentModeId":"{{{{mode}}}}","opaque":7}}}
        """);

    static async Task<AcpSession> OpenAsync(ScriptedAgent peer, AcpClient client, string id, string modes = Modes)
    {
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/new"), $$"""{"sessionId":"{{id}}","modes":{{modes}}}""");
        return await opening;
    }

    [Test]
    public async Task Set_mode_uses_setup_ids_and_only_reports_observations_not_the_requested_value()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await OpenAsync(peer, client, "s");
        if (session.Initial is not NewSessionResponse { Modes: { } raw }) throw new InvalidDataException();
        var parsed = raw.Deserialize(AcpJson.Default.SessionModeState)!;
        await Assert.That(JsonElement.DeepEquals(JsonElement.Parse(Modes),
            JsonSerializer.SerializeToElement(parsed, AcpJson.Default.SessionModeState))).IsTrue();
        var initial = session.Modes;
        await Assert.That(initial.AvailableModes is [{ Id: "a" }, { Id: "b", Name: "Next", Description: "Details" }]).IsTrue();
        await Assert.That(initial.AvailableModes[1].Extra!["extra"].GetInt32()).IsEqualTo(9);
        await Assert.That(async () => await session.SetModeAsync("B", peer.Deadline)).Throws<NotSupportedException>();
        await Assert.That(async () => await session.SetModeAsync(" ", peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await session.SetModeAsync("b", new(true))).Throws<OperationCanceledException>();
        var setting = session.SetModeAsync("b", peer.Deadline);
        var request = await peer.ReceiveAsync("session/set_mode");
        await Assert.That(JsonElement.DeepEquals(request.GetProperty("params"),
            JsonElement.Parse("""{"sessionId":"s","modeId":"b"}"""))).IsTrue();
        await peer.ReplyAsync(request, "{}");
        await setting;
        await Assert.That(session.Modes.CurrentModeId).IsEqualTo("a");
        await UpdateAsync(peer, "s", "b");
        await peer.OpenAsync(client, "barrier");
        await Assert.That(session.Modes.CurrentModeId).IsEqualTo("b");
        await Assert.That(initial.CurrentModeId).IsEqualTo("a");
    }

    [Test]
    public async Task Prompt_and_mode_reply_are_isolated_and_updates_publish_before_observers()
    {
        await using var peer = new ScriptedAgent();
        AcpSession? a = null, b = null;
        var observed = new List<(UpdateScope, string?, string?)>();
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = e =>
            {
                if (e is SessionUpdateReceived update) observed.Add((update.Scope, a!.Modes.CurrentModeId, b!.Modes.CurrentModeId));
            }
        });
        a = await OpenAsync(peer, client, "one");
        b = await OpenAsync(peer, client, "two");
        var prompts = a.PromptAsync("test", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await Assert.That(async () => await a.SetModeAsync("b", peer.Deadline)).Throws<InvalidOperationException>();
        var change = b.SetModeAsync("b", peer.Deadline);
        var set = await peer.ReceiveAsync("session/set_mode");
        await Assert.That(set.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("two");
        await UpdateAsync(peer, "two", "future");
        await UpdateAsync(peer, "one", "b");
        await peer.ReplyAsync(set, """{"_meta":{"marker":3},"currentModeId":"b"}""");
        var reply = await change;
        await Assert.That(reply.Meta!.Value.GetProperty("marker").GetInt32()).IsEqualTo(3);
        await Assert.That(reply.Extra!["currentModeId"].GetString()).IsEqualTo("b");
        await Assert.That(b.Modes.CurrentModeId).IsEqualTo("future");
        await Assert.That(async () => await b.SetModeAsync("future", peer.Deadline)).Throws<NotSupportedException>();
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        if (await prompts is not [SessionNotification { Update: CurrentModeUpdate mode }, PromptResponse])
            throw new InvalidDataException();
        await Assert.That(mode.Extra!["opaque"].GetInt32()).IsEqualTo(7);
        await Assert.That(observed is [(UpdateScope.OutsidePrompt, "a", "future"), (UpdateScope.DuringPrompt, "b", "future")]).IsTrue();
    }

    [Test]
    [Arguments("null")]
    [Arguments("""{"currentModeId":"a","availableModes":[null]}""")]
    [Arguments("""{"currentModeId":"a","availableModes":[{"id":"a"}]}""")]
    [Arguments("""{"currentModeId":"a","availableModes":[{"id":"a","name":"X"},{"id":"a","name":"Y"}]}""")]
    public async Task Bad_optional_setup_does_not_authorize_writes_or_break_the_connection(string raw)
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await OpenAsync(peer, client, "s", raw);
        await Assert.That(session.Modes.AvailableModes).IsEmpty();
        if (session.Initial is not NewSessionResponse response) throw new InvalidDataException();
        await Assert.That(response.Modes?.GetRawText() ?? "null").IsEqualTo(raw);
        await Assert.That(async () => await session.SetModeAsync("a", peer.Deadline)).Throws<NotSupportedException>();
        await peer.OpenAsync(client, "barrier");
    }

    [Test]
    public async Task Setup_stages_updates_per_ID_and_only_success_replaces_a_shared_catalog()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, new() { OnEvent = events.Add }, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"resume":{},"close":{}}}}""");
        await using var client = await connecting;
        var cwd = Environment.CurrentDirectory;
        var opening = client.CreateSessionAsync(cwd, peer.Deadline);
        var create = await peer.ReceiveAsync("session/new");
        await UpdateAsync(peer, "s", "early");
        await UpdateAsync(peer, "other", "unrelated");
        await peer.ReplyAsync(create, """{"sessionId":"s"}""");
        var original = await opening;
        await Assert.That(events.Last() is SessionOpened { Modes: { CurrentModeId: "early", AvailableModes: [] } }).IsTrue();
        await Assert.That(async () => await original.SetModeAsync("early", peer.Deadline)).Throws<NotSupportedException>();
        var loading = client.LoadSessionAsync("s", cwd, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await UpdateAsync(peer, "s", "history");
        await peer.ReplyAsync(load, $$"""{"modes":{{Modes}}}""");
        var alias = await loading;
        await Assert.That(original.Modes.CurrentModeId).IsEqualTo("a");
        var failed = client.ResumeSessionAsync("s", cwd, peer.Deadline);
        var resume = await peer.ReceiveAsync("session/resume");
        await UpdateAsync(peer, "s", "staged");
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{resume.GetProperty("id")}}},"error":{"code":-32000,"message":"failed"}}""");
        await Assert.That(async () => await failed).Throws<AcpException>();
        await Assert.That(alias.Modes is { CurrentModeId: "a", AvailableModes.Count: 2 }).IsTrue();
        var resuming = client.ResumeSessionAsync("s", cwd, peer.Deadline);
        var replacement = Modes.Replace("\"b\"", "\"c\"");
        await peer.ReplyAsync(await peer.ReceiveAsync("session/resume"), $$"""{"modes":{{replacement}}}""");
        var resumed = await resuming;
        await Assert.That(alias.Modes.AvailableModes[1].Id).IsEqualTo("c");
        await Assert.That(async () => await original.SetModeAsync("b", peer.Deadline)).Throws<NotSupportedException>();
        var closing = resumed.CloseAsync(peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/close"), "{}");
        await closing;
        var fresh = await peer.OpenAsync(client);
        await Assert.That(fresh.Modes is { CurrentModeId: null, AvailableModes: [] }).IsTrue();
        await Assert.That(async () => await alias.SetModeAsync("c", peer.Deadline)).Throws<ObjectDisposedException>();
    }
}
