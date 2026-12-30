using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class SessionLifecycleTests
{
    static async Task<AcpClient> ConnectAsync(ScriptedAgent peer, Action<AcpEvent>? report = null)
    {
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, new() { OnEvent = report }, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"list":{},"close":{}}}}""");
        return await connecting;
    }

    [Test]
    public async Task Unadvertised_operations_are_refused_locally()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        await Assert.That(async () => await client.ListSessionsAsync(cancellationToken: peer.Deadline)).Throws<NotSupportedException>();
        await Assert.That(async () => await session.CloseAsync(peer.Deadline)).Throws<NotSupportedException>();
        await peer.OpenAsync(client, "other");
    }

    [Test]
    public async Task Listing_is_explicitly_paged_and_exposes_the_child_side_of_a_link_without_opening_it()
    {
        await using var peer = new ScriptedAgent();
        var observed = new List<AcpEvent>();
        await using var client = await ConnectAsync(peer, observed.Add);
        var cwd = Environment.CurrentDirectory;
        await Assert.That(async () => await client.ListSessionsAsync("relative", cancellationToken: peer.Deadline))
            .Throws<ArgumentException>();
        var listing = client.ListSessionsAsync(cwd, cancellationToken: peer.Deadline);
        var first = await peer.ReceiveAsync("session/list");
        await Assert.That(first.GetProperty("params").GetProperty("cwd").GetString()).IsEqualTo(cwd);
        await peer.ReplyAsync(first, """
            {"sessions":[{"sessionId":"B","cwd":"/example","_meta":{"kiro":{"sessionRelationships":{"parent":"A"}}}}],"nextCursor":"next+/="}
            """);
        var page = await listing;
        await Assert.That(page.Sessions.Single().GetKiroRelationships()?.ParentSessionId).IsEqualTo("A");
        var next = client.ListSessionsAsync(cwd, page.NextCursor, peer.Deadline);
        var request = await peer.ReceiveAsync("session/list");
        await Assert.That(request.GetProperty("params").GetProperty("cursor").GetString()).IsEqualTo("next+/=");
        await peer.ReplyAsync(request, """{"sessions":[]}""");
        await Assert.That((await next).NextCursor).IsNull();
        await Assert.That(observed is [SessionsListed { Page.Sessions: [{ SessionId: "B" }] },
            SessionsListed { Page.Sessions: [] }]).IsTrue();
    }

    [Test]
    public async Task An_active_prompt_does_not_prevent_listing_opening_and_closing_another_session()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var a = await peer.OpenAsync(client, "A");
        var asking = a.PromptAsync("work", peer.Deadline).SingleAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        var listing = client.ListSessionsAsync(cancellationToken: peer.Deadline);
        var list = await peer.ReceiveAsync("session/list");
        var b = await peer.OpenAsync(client, "B");
        await peer.ReplyAsync(list, """{"sessions":[{"sessionId":"A","cwd":"/example"}]}""");
        await Assert.That((await listing).Sessions.Single().SessionId).IsEqualTo("A");
        var close = b.CloseAsync(peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/close"), "{}");
        await close;
        await Assert.That(asking.IsCompleted).IsFalse();
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        await asking;
    }

    [Test]
    public async Task Only_a_successful_close_invalidates_all_old_handles_and_waits_even_after_reload()
    {
        await using var peer = new ScriptedAgent();
        var observed = new List<AcpEvent>();
        await using var client = await ConnectAsync(peer, observed.Add);
        var a = await peer.OpenAsync(client, "A");
        var b = await peer.OpenAsync(client, "B");
        var load = client.LoadSessionAsync("A", Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/load"), """{"_meta":{"kiro":{"sessionRelationships":{}}}}""");
        var alias = await load;
        await Assert.That(alias.Initial.GetKiroRelationships() is { ParentSessionId: null }).IsTrue();
        var waiting = alias.WaitForConfigOptionAsync("model", peer.Deadline);
        var rejected = a.CloseAsync(peer.Deadline);
        var close = await peer.ReceiveAsync("session/close");
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{close.GetProperty("id").GetInt64()}}},"error":{"code":-32000,"message":"busy"}}""");
        await Assert.That(async () => await rejected).Throws<AcpException>();
        await Assert.That(a.IsClosed || waiting.IsCompleted).IsFalse();
        var closing = alias.CloseAsync(peer.Deadline);
        var accepted = await peer.ReceiveAsync("session/close");
        await Assert.That(accepted.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("A");
        await peer.ReplyAsync(accepted, "{}");
        await closing;
        await Assert.That(async () => await waiting).Throws<ObjectDisposedException>();
        await Assert.That(a.IsClosed && alias.IsClosed && !b.IsClosed).IsTrue();
        var reopened = client.LoadSessionAsync("A", Environment.CurrentDirectory, peer.Deadline);
        var loadAgain = await peer.ReceiveAsync("session/load");
        await peer.AnnounceAsync("A", "[]");
        await peer.ReplyAsync(loadAgain, "{}");
        await Assert.That((await reopened).IsClosed).IsFalse();
        await Assert.That(async () => await a.PromptAsync("stale", peer.Deadline).ToArrayAsync()).Throws<ObjectDisposedException>();
        await Assert.That(async () => await alias.SetConfigOptionAsync("mode", "x", peer.Deadline)).Throws<ObjectDisposedException>();
        await Assert.That(async () => await a.CloseAsync(peer.Deadline)).Throws<ObjectDisposedException>();
        var change = b.SetConfigOptionAsync("test", true, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/set_config_option"), """{"configOptions":[]}""");
        await change;
        await Assert.That(observed.Count(e => e is SessionClosed { SessionId: "A" })).IsEqualTo(1);
        await Assert.That(observed.Count(e => e is SessionOpened)).IsEqualTo(4);
    }

    [Test]
    public async Task Raw_notices_keep_unknown_fields_and_wire_order_but_requests_do_not_become_notices()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using (var client = await ConnectAsync(peer, events.Add))
        {
            await peer.SendAsync("""{"jsonrpc":"2.0","method":"_future/notice","params":{"added":[1,2]}}""");
            await peer.SendAsync("""{"jsonrpc":"2.0","method":"_future/request","id":7,"params":{}}""");
            await Assert.That((await peer.ReceiveAsync()).GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
            await peer.SendAsync("""{"jsonrpc":"2.0","method":"_future/empty"}""");
            await peer.OpenAsync(client);
        }
        await Assert.That(events is [ExtensionNotification { Method: "_future/notice" },
            ExtensionNotification { Params.ValueKind: JsonValueKind.Undefined }, SessionOpened, ConnectionEnded { Error: null }]).IsTrue();
        if (events[0] is not ExtensionNotification note) throw new InvalidDataException();
        await Assert.That(note.Params.GetProperty("added")[1].GetInt32()).IsEqualTo(2);
    }
}
