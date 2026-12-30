using Acp.Kiro;

namespace Acp.Tests;

public class KiroConductorTests
{
    const string Switch = """{"id":"sessionToolsConductor","type":"select","name":"Conductor","currentValue":"off","options":[{"value":"on","name":"On"},{"value":"off","name":"Off"}]}""";
    const string Offered = """{"jsonrpc":"2.0","method":"_kiro/progressive_context/items_changed","params":{"sessionId":"A","status":"success","items":[{"type":"skill","name":"conductor","uri":"bundled://conductor"}]}}""";
    const string Activated = """{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"upserted":[{"sessionId":"A","conductorActivated":true}]}}""";
    static string On => Switch.Replace("\"currentValue\":\"off\"", "\"currentValue\":\"on\"");

    [Test]
    public async Task Startup_settings_are_sparse_requests_not_proof_of_enabled_tools()
    {
        await using var peer = new ScriptedAgent();
        var monitor = new KiroSessionMonitor(_ => { });
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe }, loadSession: true);
        var tools = new KiroSessionTools(Awareness: true, Messaging: true, Local: false, Conductor: true);
        var creating = client.CreateKiroSessionAsync(Environment.CurrentDirectory, tools, peer.Deadline);
        var create = await peer.ReceiveAsync("session/new");
        var sent = create.GetProperty("params").GetProperty("_meta").GetProperty("kiro").GetProperty("settings").GetProperty("sessionTools");
        await Assert.That(sent.GetProperty("awareness").GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(sent.GetProperty("messaging").GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(sent.GetProperty("local").GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(sent.TryGetProperty("cloud", out _)).IsFalse();
        await peer.ReplyAsync(create, $$"""{"sessionId":"A","configOptions":[{{Switch}}]}""");
        var a = await creating;
        await Assert.That(a.GetKiroSessionTools() is { Conductor: false, Awareness: null, Cloud: null }).IsTrue();
        await peer.SendAsync(Activated);
        var loading = client.LoadKiroSessionAsync("A", Environment.CurrentDirectory, tools, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        var settings = load.GetProperty("params").GetProperty("_meta").GetProperty("kiro").GetProperty("settings");
        await Assert.That(settings.GetProperty("sessionTools").GetRawText()).IsEqualTo(sent.GetRawText());
        await peer.AnnounceAsync("A", $"[{On}]");
        await peer.ReplyAsync(load, "{}");
        await loading;
        await Assert.That(monitor.GetConductorState("A") is { Enabled: true, Offered: null, Activated: true }).IsTrue();
        await peer.OpenAsync(client, "fence"); // no hidden prompt, write, or disclosure
    }

    [Test]
    public async Task Offering_can_precede_the_write_reply_and_activation_is_separate_from_both()
    {
        await using var peer = new ScriptedAgent();
        var states = new List<KiroConductorState>();
        var monitor = new KiroSessionMonitor(item => { if (item is KiroConductorState s) states.Add(s); });
        await using var client = await peer.ConnectAsync(new() { OnEvent = monitor.Observe });
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/new"), $$"""{"sessionId":"A","configOptions":[{{Switch}}]}""");
        var a = await opening;
        var changing = a.SetKiroSessionToolAsync(KiroSessionTool.Conductor, true, peer.Deadline);
        var request = await peer.ReceiveAsync("session/set_config_option");
        var args = request.GetProperty("params");
        await Assert.That(args.GetProperty("configId").GetString()).IsEqualTo("sessionToolsConductor");
        await Assert.That(args.GetProperty("value").GetString()).IsEqualTo("on");
        await peer.SendAsync(Offered.Replace("bundled://", "file:///"));
        await peer.SendAsync(Offered.Replace("\"uri\":", "\"unknown\":"));
        await peer.SendAsync(Offered);
        await peer.ReplyAsync(request, $$"""{"configOptions":[{{On}}]}""");
        await Assert.That((await changing).Conductor).IsTrue();
        await peer.SendAsync(Activated);
        await peer.SendAsync(Activated.Replace("\"conductorActivated\":true", "\"status\":\"idle\""));
        await peer.SendAsync(Offered.Replace("\"A\"", "\"B\""));
        await peer.SendAsync(Offered.Replace("\"success\"", "\"failure\""));
        await peer.AnnounceAsync("A", "[]");
        await peer.OpenAsync(client, "fence");
        await Assert.That(states is [
            { Enabled: false, Offered: null, Activated: null }, { Enabled: false, Offered: false },
            { Enabled: false, Offered: null }, { Enabled: false, Offered: true },
            { Enabled: true, Offered: true, Activated: null },
            { SessionId: "A", Activated: true }, { SessionId: "B", Offered: true, Activated: null },
            { SessionId: "A", Enabled: true, Offered: null, Activated: true },
            { SessionId: "A", Enabled: null, Offered: null, Activated: true }]).IsTrue();
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"deleted":["A"]}}""");
        await peer.OpenAsync(client, "last");
        await Assert.That(monitor.GetConductorState("A").Activated).IsNull();
        await Assert.That(monitor.GetConductorState("B").Offered).IsTrue();
    }

    [Test]
    public async Task Malformed_unavailable_and_unconfirmed_switches_do_not_prompt_or_retry()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var a = await peer.OpenAsync(client, "A");
        foreach (var options in new[] { "[]", $"[{Switch},{Switch}]", "[" + Switch.Replace("\"value\":\"on\"", "\"value\":\"other\"") + "]",
            """[{"id":"sessionToolsConductor","type":"boolean","name":"Bad","currentValue":true}]""" })
        {
            await peer.AnnounceAsync("A", options);
            await peer.SendAsync("""{"jsonrpc":"2.0","method":"_fixture/barrier","id":"fence"}""");
            await peer.ReceiveAsync();
            await Assert.That(async () => await a.SetKiroSessionToolAsync(KiroSessionTool.Conductor, true, peer.Deadline))
                .Throws<NotSupportedException>();
        }
        await peer.AnnounceAsync("A", $"[{Switch}]");
        await a.WaitForConfigOptionsAsync(_ => a.GetKiroSessionTools().Conductor == false, peer.Deadline);
        var write = a.SetKiroSessionToolAsync(KiroSessionTool.Conductor, true, peer.Deadline);
        var request = await peer.ReceiveAsync("session/set_config_option");
        await peer.AnnounceAsync("A", $"[{On}]");
        await peer.ReplyAsync(request, """{"configOptions":[]}""");
        await Assert.That(async () => await write).Throws<KiroSelectionException>();
        await peer.OpenAsync(client, "next");
    }
}
