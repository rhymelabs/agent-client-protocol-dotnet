using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class KiroReportingTests
{
    [Test]
    public async Task Only_advertised_extensions_and_boolean_capabilities_are_recognized()
    {
        await using var peer = new ScriptedAgent();
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, cancellationToken: peer.Deadline);
        var request = await peer.ReceiveAsync("initialize");
        const string reply = """
            {"protocolVersion":1,"agentCapabilities":{"_meta":{"kiro":{
              "sharedModelPicker":true,"modelFallbackReporting":"true",
              "extensionMethods":["_kiro/session/context",false,"_kiro/events/list"]}}}}
            """;
        await peer.ReplyAsync(request, reply.ReplaceLineEndings(""));
        await using var client = await connecting;
        var capabilities = client.Agent.GetKiroCapabilities();
        await Assert.That(capabilities.SharedModelPicker).IsTrue();
        await Assert.That(capabilities.ModelFallbackReporting).IsFalse();
        await Assert.That(capabilities.ExtensionMethods.Contains("_kiro/session/context")).IsTrue();
        await Assert.That(capabilities.ExtensionMethods.Contains("_kiro/SESSION/context")).IsFalse();
        await Assert.That(capabilities.ExtensionMethods.Contains("_kiro/session/compact")).IsFalse();
    }

    [Test]
    public async Task Fallback_and_routing_are_not_configuration_changes_or_terminal_events()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        const string options = """[{"type":"select","name":"Model","id":"model","currentValue":"auto","options":[{"name":"Auto","value":"auto"}]}]""";
        await peer.AnnounceAsync("s", options);
        var configuring = session.SelectKiroModelAsync("auto", cancellationToken: peer.Deadline);
        var model = await peer.ReceiveAsync("session/set_config_option");
        await peer.ReplyAsync(model, $$"""{"configOptions":{{options}}}""");
        var selection = await configuring;
        var reading = selection.PromptAsync("Test", peer.Deadline).ToArrayAsync().AsTask();
        var prompt = await peer.ReceiveAsync("session/prompt");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"other","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"model_fallback","from":"elsewhere"}}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"model_routed","message":"Routing selected"}}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"model_fallback","from":"atlas","trigger":"availability","reason":"capacity","agentSubtaskId":"a"}}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"turn_end"}}}}}""");
        await peer.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        var items = await reading;
        var events = items.Select(item => item is SessionNotification note ? note.GetKiroModelEvent() : null).ToArray();
        await Assert.That(events is [KiroModelRouted { SessionId: "s", Message: "Routing selected" },
            KiroModelFallback { SessionId: "s", From: "atlas", To: null, Reason: "capacity", AgentSubtaskId: "a" }, null, null]).IsTrue();
        await Assert.That(items.Last() is PromptResponse { StopReason: "end_turn" }).IsTrue();
        await Assert.That(selection.Confirmed.CurrentModelId).IsEqualTo("auto");
        await Assert.That((await session.GetKiroModelsAsync(peer.Deadline)).CurrentModelId).IsEqualTo("auto");
    }
}
