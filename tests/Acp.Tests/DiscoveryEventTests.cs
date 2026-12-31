using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class DiscoveryEventTests
{
    const string Method = "_kiro/events/list";
    const string Sources = """[{"source":"mcp/sample","label":"Sample","types":[{"name":"changed","description":"A change","extra":1}]}]""";

    static async Task<AcpClient> ConnectAsync(ScriptedAgent peer)
    {
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, cancellationToken: peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"_meta":{"kiro":{"extensionMethods":["_kiro/events/list"]}}}}""");
        return await connecting;
    }

    [Test]
    public async Task A_push_does_not_advertise_list_or_supply_missing_subscriptions()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroEventInventory>();
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = item =>
            {
                if (item is ExtensionNotification note && note.GetKiroEventStatus() is { } report) events.Add(report);
            }
        });
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","method":"_kiro/events/status","params":{"sessionId":"a","sources":{{{Sources}}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/events/status","params":{"sessionId":"b","sources":[],"subscriptions":[]}}""");
        await peer.OpenAsync(client, "a");
        await Assert.That(events is [
            { SessionId: "a", Sources: [{ Source: "mcp/sample", Label: "Sample", Types: [{ Name: "changed", Description: "A change" }] }], Subscriptions: null },
            { SessionId: "b", Sources: [], Subscriptions: [] }]).IsTrue();
        await Assert.That(events[0].Sources[0].Types[0].Fields.GetProperty("extra").GetInt32()).IsEqualTo(1);
        await Assert.That(async () => await client.ListKiroEventSourcesAsync("a", peer.Deadline)).Throws<NotSupportedException>();
        await peer.OpenAsync(client, "fence");
    }

    [Test]
    public async Task Lists_use_only_the_requested_id_and_keep_out_of_order_results_separate()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var first = client.ListKiroEventSourcesAsync("a\"1", peer.Deadline);
        var request = await peer.ReceiveAsync(Method);
        await Assert.That(JsonElement.DeepEquals(request.GetProperty("params"), JsonElement.Parse("""{"sessionId":"a\"1"}"""))).IsTrue();
        var second = client.ListKiroEventSourcesAsync("b", peer.Deadline);
        var other = await peer.ReceiveAsync(Method);
        await Assert.That(other.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("b");
        await peer.ReplyAsync(other, """{"sources":[],"subscriptions":[]}""");
        await peer.ReplyAsync(request, $$"""{"sources":{{Sources}},"subscriptions":[{"id":"opaque","future":true}],"revision":4}""");
        await Assert.That(await second is { SessionId: "b", Sources: [], Subscriptions: [] }).IsTrue();
        var inventory = await first;
        await Assert.That(inventory is { SessionId: "a\"1", Sources: [{ Source: "mcp/sample" }], Subscriptions.Count: 1 }).IsTrue();
        await Assert.That(inventory.Subscriptions![0].GetProperty("id").GetString()).IsEqualTo("opaque");
        await Assert.That(inventory.Fields.GetProperty("revision").GetInt32()).IsEqualTo(4);
    }

    [Test]
    public async Task Invalid_arguments_and_pre_cancelled_calls_never_write_and_agent_errors_are_not_retried()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        await Assert.That(async () => await client.ListKiroEventSourcesAsync(" ", peer.Deadline)).Throws<ArgumentException>();
        await Assert.That(async () => await client.ListKiroEventSourcesAsync("a", new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        var listing = client.ListKiroEventSourcesAsync("b", peer.Deadline);
        var request = await peer.ReceiveAsync(Method);
        await Assert.That(request.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("b");
        var id = request.GetProperty("id").GetInt64();
        await peer.SendAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32603,"message":"unavailable","data":{"reason":"future"}}}""");
        var error = await Assert.That(async () => await listing).Throws<AcpException>();
        await Assert.That(error!.Code).IsEqualTo(-32603);
        await Assert.That(error.ErrorData.GetProperty("reason").GetString()).IsEqualTo("future");
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Invalid_or_cross_session_results_are_not_empty_catalogs()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        foreach (var data in new[] { "{}", """{"sessionId":"other","sources":[],"subscriptions":[]}""",
            """{"sessionId":null,"sources":[]}""", """{"sources":[],"subscriptions":{}}""",
            """{"sources":[{"label":"not an ID","types":[]}]}""", """{"sources":[{"source":"x","types":[{}]}]}""" })
        {
            var listing = client.ListKiroEventSourcesAsync("a", peer.Deadline);
            await peer.ReplyAsync(await peer.ReceiveAsync(Method), data);
            await Assert.That(async () => await listing).Throws<InvalidDataException>();
        }
        await peer.OpenAsync(client);
    }
}
