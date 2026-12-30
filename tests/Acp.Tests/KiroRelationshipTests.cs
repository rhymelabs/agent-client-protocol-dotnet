using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class KiroRelationshipTests
{
    const string Method = "_kiro/session/recordRelationship";
    const string Linked = """{"parentSessionId":"A","childSessionId":"B","_meta":{"kiro":{"parentSessionRelationships":{},"childSessionRelationships":{"parent":"A"}}}}""";

    static async Task<AcpClient> ConnectAsync(ScriptedAgent peer, Action<AcpEvent>? observe = null)
    {
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, new() { OnEvent = observe }, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"list":{}},"_meta":{"kiro":{"extensionMethods":["_kiro/session/recordRelationship"]}}}}""");
        return await connecting;
    }

    [Test]
    public async Task Unadvertised_links_self_links_and_nonextension_methods_never_reach_the_agent()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        await Assert.That(async () => await client.RecordKiroRelationshipAsync("a", "b", KiroRelationshipAction.Enable, peer.Deadline))
            .Throws<NotSupportedException>();
        await Assert.That(async () => await client.RecordKiroRelationshipAsync("a", "a", KiroRelationshipAction.Enable, peer.Deadline))
            .Throws<ArgumentException>();
        await Assert.That(async () => await client.CallExtensionAsync("session/prompt", JsonElement.Parse("{}"), peer.Deadline))
            .Throws<ArgumentException>();
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Link_and_unlink_check_the_child_not_a_list_of_children_on_the_parent()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        await using var client = await ConnectAsync(peer, new KiroSessionMonitor(events.Add).Observe);
        var linking = client.RecordKiroRelationshipAsync("A", "B", KiroRelationshipAction.Enable, peer.Deadline);
        var request = await peer.ReceiveAsync(Method);
        var args = request.GetProperty("params");
        await Assert.That(JsonElement.DeepEquals(args,
            JsonElement.Parse("""{"parentSessionId":"A","childSessionId":"B","action":"enable"}"""))).IsTrue();
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"upserted":[{"sessionId":"B","sessionRelationships":{"parent":"A"}}]}}""");
        await peer.ReplyAsync(request, Linked);
        await Assert.That(await linking is KiroRelationshipRecorded { Action: KiroRelationshipAction.Enable,
            Parent.ParentSessionId: null, Child.ParentSessionId: "A" }).IsTrue();
        await Assert.That(events is [KiroSessionPatch { SessionId: "B", Relationships.ParentSessionId: "A" }]).IsTrue();
        var unlink = client.RecordKiroRelationshipAsync("A", "B", KiroRelationshipAction.Disable, peer.Deadline);
        var remove = await peer.ReceiveAsync(Method);
        await Assert.That(remove.GetProperty("params").GetProperty("action").GetString()).IsEqualTo("disable");
        await peer.ReplyAsync(remove, Linked.Replace("{\"parent\":\"A\"}", "{}"));
        await Assert.That(await unlink is KiroRelationshipRecorded { Child.ParentSessionId: null }).IsTrue();
    }

    [Test]
    [Arguments("link_ineligible")]
    [Arguments("parent_conflict")]
    [Arguments("outcome_unknown")]
    [Arguments("new_reason")]
    public async Task Relationship_errors_preserve_structured_reasons_and_never_retry(string reason)
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var change = client.RecordKiroRelationshipAsync("A", "B", KiroRelationshipAction.Enable, peer.Deadline);
        var id = (await peer.ReceiveAsync(Method)).GetProperty("id").GetInt64();
        await peer.SendAsync($$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"error":{"code":-32000,"message":"not a discriminator","data":{"errorType":"SessionRelationshipError","reason":"{{{{reason}}}}"}}}""");
        var result = await change;
        if (reason is "parent_conflict" or "link_ineligible")
            await Assert.That(result is KiroRelationshipRefused { Error.Code: -32000 } refused && refused.Reason == reason).IsTrue();
        else
            await Assert.That(result is KiroRelationshipUnconfirmed unknown && unknown.Reason == reason).IsTrue();
        await peer.OpenAsync(client);
    }

    [Test]
    public async Task Mismatched_endpoints_stale_links_and_missing_projections_are_not_confirmations()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        foreach (var payload in new[] { Linked.Replace("\"B\"", "\"C\""), Linked.Replace("\"parent\":\"A\"", "\"parent\":\"C\""),
            Linked.Replace("childSessionRelationships", "future"), Linked.Replace("{\"parent\":\"A\"}", "{}") })
        {
            var task = client.RecordKiroRelationshipAsync("A", "B", KiroRelationshipAction.Enable, peer.Deadline);
            await peer.ReplyAsync(await peer.ReceiveAsync(Method), payload);
            await Assert.That(await task is KiroRelationshipUnconfirmed).IsTrue();
        }
    }

    [Test]
    public async Task Roster_reconstructs_two_hops_and_partial_patches_do_not_drop_settings_or_activation()
    {
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(events.Add);
        await using var client = await ConnectAsync(peer, monitor.Observe);
        var listing = client.GetKiroRosterAsync(cancellationToken: peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/list"),
            """{"sessions":[{"sessionId":"A","cwd":"/root","_meta":{"kiro":{"sessionRelationships":{}}}},{"sessionId":"B","cwd":"/root","_meta":{"kiro":{"sessionRelationships":{"parent":"A"},"sessionTools":{"messaging":{"enabled":true}},"description":"pending","conductorActivated":true}}}],"nextCursor":"cursor:2"}""");
        var next = await peer.ReceiveAsync("session/list");
        await Assert.That(next.GetProperty("params").GetProperty("cursor").GetString()).IsEqualTo("cursor:2");
        await peer.ReplyAsync(next, """{"sessions":[{"sessionId":"C","cwd":"/root","_meta":{"kiro":{"sessionRelationships":{"parent":"B"}}}}]}""");
        var roster = await listing;
        var middle = roster[roster["C"].Relationships!.ParentSessionId!];
        await Assert.That(middle.Relationships?.ParentSessionId).IsEqualTo("A");
        await Assert.That(monitor.GetConductorState("B") is { Activated: true, Offered: null, Enabled: null }).IsTrue();
        var changed = middle.Apply(new("B", JsonElement.Parse("""{"sessionTools":{"local":{"enabled":false}},"status":"idle"}""")));
        await Assert.That(changed is { Description: "pending", Status: "idle", ConductorActivated: true,
            ReportedTools: { Messaging: true, Local: false }, Relationships.ParentSessionId: "A" }).IsTrue();
        var removed = changed.Apply(new("B", JsonElement.Parse("""{"sessionRelationships":{},"description":null}""")));
        await Assert.That(removed is { Description: null, Relationships: { ParentSessionId: null } }).IsTrue();
        await Assert.That(() => changed.Apply(new("C", JsonElement.Parse("{}")))).Throws<ArgumentException>();
    }

    [Test]
    public async Task Repeating_cursor_does_not_spin_or_return_partial_roster()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await ConnectAsync(peer);
        var listing = client.GetKiroRosterAsync(cancellationToken: peer.Deadline);
        for (int i = 0; i < 2; i++)
            await peer.ReplyAsync(await peer.ReceiveAsync("session/list"), """{"sessions":[],"nextCursor":"loop"}""");
        await Assert.That(async () => await listing).Throws<InvalidDataException>();
    }
}
