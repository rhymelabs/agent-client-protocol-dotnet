using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class DiscoveryConfigurationTests
{
    const string Mode = """{"type":"select","id":"mode","name":"Mode","currentValue":"future","options":[{"group":"g","name":"Group","options":[{"name":"Plan","value":"plan"},{"name":"New","value":"future","additional":7}]}]}""";

    static string Select(string id, string value) =>
        $$"""{"type":"select","id":"{{id}}","name":"Setting","currentValue":"{{value}}","options":[{"name":"Value","value":"{{value}}"}]}""";

    [Test]
    public async Task Read_configuration_uses_one_replacement_snapshot_and_keeps_unknown_choices()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        var request = await peer.ReceiveAsync("session/new");
        var catalog = string.Join(',', Mode, Select("thinking", "on"), Select("autopilot", "off"),
            Select("memoryReflection", "off"), Select("contentCollection", "disabled"),
            Select("outputStyle", "concise"), Select("workflowLaunch", "when-asked"));
        await peer.ReplyAsync(request, $$"""{"sessionId":"a","configOptions":[{{catalog}}]}""");
        var session = await opening;
        var initial = session.GetKiroConfiguration();
        await Assert.That(initial is { SessionId: "a", Thinking.CurrentValue: "on", Autopilot.CurrentValue: "off",
            MemoryReflection.CurrentValue: "off", ContentCollection.CurrentValue: "disabled", OutputStyle.CurrentValue: "concise",
            WorkflowLaunch.CurrentValue: "when-asked", Mode: { CurrentValue: "future", Choices: [{ Value: "plan" }, { Name: "New" }] } }).IsTrue();
        await Assert.That(initial.Mode!.Choices[1].Extra!["additional"].GetInt32()).IsEqualTo(7);
        await peer.AnnounceAsync("a", $"[{Select("contentCollection", "future")}]");
        await peer.AnnounceAsync("b", $"[{Mode}]");
        await peer.OpenAsync(client, "fence");
        await Assert.That(session.GetKiroConfiguration() is { ContentCollection.CurrentValue: "future", Mode: null,
            Thinking: null, MemoryReflection: null, Autopilot: null, OutputStyle: null, WorkflowLaunch: null }).IsTrue();
        await Assert.That(initial.ContentCollection!.CurrentValue).IsEqualTo("disabled");
    }

    [Test]
    public async Task Inconsistent_selectors_are_isolated_from_valid_siblings_and_raw_options_survive()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        var catalog = string.Join(',', Mode, Mode, Select("thinking", "on").Replace("\"value\":\"on\"", "\"value\":\"off\""),
            """{"type":"boolean","id":"memoryReflection","name":"Memory","currentValue":false}""",
            """{"type":"future","id":"autopilot","currentValue":"on"}""",
            """{"type":"select","id":"contentCollection","name":"Collection","currentValue":"a","options":[{"name":"X","value":"a"},{"name":"Y","value":"a"}]}""",
            """{"type":"select","id":"outputStyle","name":"Style","currentValue":"x","options":[{"name":"X"}]}""",
            Select("workflowLaunch", "future"));
        await peer.AnnounceAsync(session.Id, $"[{catalog}]");
        await session.WaitForConfigOptionAsync("workflowLaunch", peer.Deadline);
        await Assert.That(session.GetKiroConfiguration() is { Mode: null, Thinking: null, MemoryReflection: null,
            Autopilot: null, ContentCollection: null, OutputStyle: null, WorkflowLaunch.CurrentValue: "future" }).IsTrue();
        await Assert.That(session.ConfigOptions[4] is UnknownSessionConfigOption { Discriminator: "future" }).IsTrue();
    }

    [Test]
    public async Task Reload_only_publishes_replayed_selectors_after_success()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(loadSession: true);
        var session = await peer.OpenAsync(client);
        await peer.AnnounceAsync(session.Id, $"[{Mode}]");
        await session.WaitForConfigOptionAsync("mode", peer.Deadline);
        var failed = client.LoadSessionAsync(session.Id, Environment.CurrentDirectory, peer.Deadline);
        var request = await peer.ReceiveAsync("session/load");
        await peer.AnnounceAsync(session.Id, "[]");
        var id = request.GetProperty("id").GetInt64();
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32000,"message":"failed"}}""");
        await Assert.That(async () => await failed).Throws<AcpException>();
        await Assert.That(session.GetKiroConfiguration().Mode?.CurrentValue).IsEqualTo("future");
        var loading = client.LoadSessionAsync(session.Id, Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        await peer.AnnounceAsync(session.Id, $"[{Select("thinking", "off")}]");
        await peer.ReplyAsync(load, "{}");
        var loaded = await loading;
        await Assert.That(loaded.GetKiroConfiguration() is { Mode: null, Thinking.CurrentValue: "off" }).IsTrue();
    }
}
