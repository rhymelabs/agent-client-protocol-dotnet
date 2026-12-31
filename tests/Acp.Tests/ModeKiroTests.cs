using System.Text.Json;
using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class ModeKiroTests
{
    const string Selector = """{"type":"select","id":"mode","name":"Mode","currentValue":"first","options":[{"group":"g","name":"Group","options":[{"name":"One","value":"first"},{"name":"Two","value":"other","extra":5}]}]}""";
    const string Standard = """{"currentModeId":"first","availableModes":[{"name":"One","id":"first"},{"name":"Two","id":"other"}]}""";

    [Test]
    public async Task Selector_uses_only_config_and_confirms_grouped_values_without_changing_standard_modes()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/new"), $$"""{"sessionId":"s","modes":{{Standard}}}""");
        var session = await opening;
        await Assert.That(async () => await session.SetKiroModeAsync("other", peer.Deadline)).Throws<NotSupportedException>();
        await peer.AnnounceAsync("s", $"[{Selector}]");
        await session.WaitForConfigOptionAsync("mode", peer.Deadline);
        await Assert.That(async () => await session.SetKiroModeAsync("Other", peer.Deadline)).Throws<NotSupportedException>();
        var change = session.SetKiroModeAsync("other", peer.Deadline);
        var request = await peer.ReceiveAsync("session/set_config_option");
        await Assert.That(JsonElement.DeepEquals(request.GetProperty("params"),
            JsonElement.Parse("""{"sessionId":"s","configId":"mode","value":"other"}"""))).IsTrue();
        var confirmed = Selector.Replace("\"currentValue\":\"first\"", "\"currentValue\":\"other\"");
        await peer.ReplyAsync(request, $$"""{"configOptions":[{{confirmed}}]}""");
        var selected = await change;
        await Assert.That(selected.CurrentValue).IsEqualTo("other");
        await Assert.That(selected.Choices[1].Extra!["extra"].GetInt32()).IsEqualTo(5);
        await Assert.That(session.Modes.CurrentModeId).IsEqualTo("first");
        await peer.OpenAsync(client, "barrier");
    }

    [Test]
    [Arguments("duplicate")]
    [Arguments("malformed")]
    [Arguments("ignored")]
    [Arguments("missing")]
    [Arguments("error")]
    public async Task Invalid_selector_or_unconfirmed_write_never_triggers_a_fallback(string scenario)
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        var rows = scenario switch
        {
            "duplicate" => $"{Selector},{Selector}",
            "malformed" => Selector.Replace("\"value\":\"first\"", "\"value\":\"other\""),
            _ => Selector
        };
        await peer.AnnounceAsync("s", $"[{rows}]");
        await session.WaitForConfigOptionAsync("mode", peer.Deadline);
        await Assert.That(async () => await session.SetModeAsync("other", peer.Deadline)).Throws<NotSupportedException>();
        var setting = session.SetKiroModeAsync("other", peer.Deadline);
        if (scenario is "duplicate" or "malformed")
            await Assert.That(async () => await setting).Throws<NotSupportedException>();
        else
        {
            var request = await peer.ReceiveAsync("session/set_config_option");
            if (scenario == "error")
            {
                await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{request.GetProperty("id")}}},"error":{"code":-32000,"message":"failed"}}""");
                await Assert.That(async () => await setting).Throws<AcpException>();
            }
            else
            {
                var reply = scenario == "ignored" ? Selector : "";
                await peer.ReplyAsync(request, $$"""{"configOptions":[{{reply}}]}""");
                await Assert.That(async () => await setting).Throws<KiroSelectionException>();
            }
        }
        await peer.OpenAsync(client, "barrier");
    }
}
