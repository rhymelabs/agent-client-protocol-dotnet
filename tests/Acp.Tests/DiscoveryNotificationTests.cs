using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class DiscoveryNotificationTests
{
    [Test]
    public async Task Mcp_reports_keep_server_states_details_and_errors_per_session()
    {
        await using var peer = new ScriptedAgent();
        var reports = new List<KiroMcpStatus>();
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = item =>
            {
                if (item is ExtensionNotification note && note.GetKiroMcpStatus() is { } report) reports.Add(report);
            }
        });
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/mcp/status","params":{"sessionId":"a","servers":[{"name":"one","status":"connecting"}]}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/mcp/status","params":{"sessionId":"b","servers":[]}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/mcp/status","params":{"sessionId":"a","servers":[{"name":"one","status":"connected","resources":[],"resourceTemplates":[],"prompts":[],"tools":[{"name":"example"}]},{"name":"two","status":"failed","error":{"detail":4}},{"name":"three","status":"future","opaque":true}],"extra":5}}""");
        await peer.OpenAsync(client);
        await Assert.That(reports is [
            { SessionId: "a", Servers: [{ Name: "one", Status: "connecting", Tools.ValueKind: JsonValueKind.Undefined }] },
            { SessionId: "b", Servers: [] },
            { SessionId: "a", Servers: [{ Status: "connected" }, { Name: "two", Status: "failed" }, { Status: "future" }] }]).IsTrue();
        var servers = reports[2].Servers;
        await Assert.That(servers[0].Tools[0].GetProperty("name").GetString()).IsEqualTo("example");
        await Assert.That(servers[0].Resources.GetArrayLength()).IsEqualTo(0);
        await Assert.That(servers[1].Error.GetProperty("detail").GetInt32()).IsEqualTo(4);
        await Assert.That(servers[2].Fields.GetProperty("opaque").GetBoolean()).IsTrue();
        await Assert.That(reports[2].Fields.GetProperty("extra").GetInt32()).IsEqualTo(5);
    }

    [Test]
    public async Task Resource_catalogs_distinguish_empty_unknown_and_unsuccessful_reports()
    {
        await using var peer = new ScriptedAgent();
        var reports = new List<KiroResourceInventory>();
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = item =>
            {
                if (item is ExtensionNotification note && note.GetKiroResources() is { } report) reports.Add(report);
            }
        });
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/progressive_context/items_changed","params":{"sessionId":"a","status":"success","items":[{"type":"skill","name":"example","uri":"bundled://example"},{"type":"future","other":7}]}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/powers/items_changed","params":{"sessionId":"a","status":"success","powers":[]}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/steering/documents_changed","params":{"sessionId":"b","status":"success","documents":[{"type":"steering","scope":"test","inclusion":"future"}]}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/powers/items_changed","params":{"sessionId":"a","status":"pending","powers":[],"error":"opaque"}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/powers/items_changed","params":{"sessionId":"a","status":"success","items":[]}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/steering/documents_changed","params":{"sessionId":"b"}}""");
        await peer.OpenAsync(client);
        await Assert.That(reports is [
            { SessionId: "a", Catalog: KiroResourceCatalog.ProgressiveContext, Items: [{ Name: "example", Uri: "bundled://example" }, { Type: "future" }] },
            { Catalog: KiroResourceCatalog.Powers, Items: [] },
            { SessionId: "b", Catalog: KiroResourceCatalog.Steering, Items: [{ Scope: "test", Inclusion: "future" }] },
            { Status: "pending", Items: null }, { Status: "success", Items: null }, { Status: null, Items: null }]).IsTrue();
        await Assert.That(reports[0].Items![1].Fields.GetProperty("other").GetInt32()).IsEqualTo(7);
        await Assert.That(reports[3].Fields.GetProperty("error").GetString()).IsEqualTo("opaque");
    }

    [Test]
    public async Task Lookalike_unscoped_and_malformed_notifications_are_not_projected()
    {
        foreach (var note in new[]
        {
            new ExtensionNotification("_kiro/events/list", JsonElement.Parse("""{"sessionId":"a","sources":[],"servers":[]}""")),
            new ExtensionNotification("_kiro/events/status", JsonElement.Parse("""{"sources":[]}""")),
            new ExtensionNotification("_kiro/events/status", JsonElement.Parse("""{"sessionId":"a","sources":[null]}""")),
            new ExtensionNotification("_kiro/mcp/status", JsonElement.Parse("""{"sessionId":" ","servers":[]}""")),
            new ExtensionNotification("_kiro/mcp/status", JsonElement.Parse("""{"sessionId":"a","servers":[{"status":"connected"}]}""")),
            new ExtensionNotification("_kiro/mcp/status", default),
            new ExtensionNotification("_kiro/powers/items_changed", JsonElement.Parse("""{"status":"success","powers":[]}""")),
            new ExtensionNotification("_kiro/other/items_changed", JsonElement.Parse("""{"sessionId":"a","status":"success","items":[]}"""))
        })
        {
            await Assert.That(note.GetKiroEventStatus()).IsNull();
            await Assert.That(note.GetKiroMcpStatus()).IsNull();
            await Assert.That(note.GetKiroResources()).IsNull();
        }
    }
}
