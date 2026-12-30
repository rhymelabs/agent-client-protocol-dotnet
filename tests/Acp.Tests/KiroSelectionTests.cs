using System.Text.Json;
using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class KiroSelectionTests
{
    static string Options(string current, string levels, string? effort = null)
    {
        const string model = """
            {"id":"model","type":"select","name":"Model","currentValue":"CURRENT","options":[
              {"value":"auto","name":"Auto"},
              {"value":"atlas","name":"Atlas","_meta":{"kiro":{"effortLevels":LEVELS,"defaultEffortLevel":"low"}}}]}
            """;
        const string selector = """
            {"id":"effortLevel","type":"select","name":"Effort","currentValue":"EFFORT","options":[
              {"name":"Low","value":"low"},{"name":"High","value":"high"}]}
            """;
        string rows = model.Replace("CURRENT", current).Replace("LEVELS", levels);
        if (effort != null) rows += "," + selector.Replace("EFFORT", effort);
        return "[" + rows.ReplaceLineEndings("") + "]";
    }

    const string Low = """["low"]""";
    const string Both = """["low","high"]""";

    static async Task<JsonElement> ExpectWriteAsync(ScriptedAgent peer, string configId, string value)
    {
        var request = await peer.ReceiveAsync("session/set_config_option");
        var args = request.GetProperty("params");
        await Assert.That(args.GetProperty("sessionId").GetString()).IsEqualTo("s");
        await Assert.That(args.GetProperty("configId").GetString()).IsEqualTo(configId);
        await Assert.That(args.GetProperty("value").GetString()).IsEqualTo(value);
        await Assert.That(args.TryGetProperty("type", out _)).IsFalse();
        return request;
    }

    static Task AckAsync(ScriptedAgent peer, JsonElement request, string options) =>
        peer.ReplyAsync(request, $$"""{"configOptions":{{options}}}""");

    [Test]
    [Arguments("unknown-model", 0)]
    [Arguments("ignored-model", 1)]
    [Arguments("effort-removed", 1)]
    [Arguments("effort-malformed", 1)]
    [Arguments("effort-not-advertised", 1)]
    [Arguments("ignored-effort", 2)]
    [Arguments("missing-effort", 2)]
    [Arguments("different-model", 2)]
    public async Task Invalid_configuration_stops_at_the_first_unconfirmed_write(string scenario, int writes)
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        await peer.AnnounceAsync("s", Options("auto", Both));
        var target = scenario == "unknown-model" ? "missing" : "atlas";
        var selecting = session.SelectKiroModelAsync(target, "high", peer.Deadline);
        if (writes > 0)
        {
            string next = scenario switch
            {
                "ignored-model" => Options("auto", Both),
                "effort-removed" => Options("atlas", Low, "low"),
                "effort-malformed" => Options("atlas", "[\"high\", 1]", "low"),
                "effort-not-advertised" => Options("atlas", Both),
                _ => Options("atlas", Both, "low")
            };
            await AckAsync(peer, await ExpectWriteAsync(peer, "model", "atlas"), next);
        }
        if (writes == 2)
        {
            string? finalEffort = scenario switch { "ignored-effort" => "low", "missing-effort" => null, _ => "high" };
            var next = Options(scenario == "different-model" ? "auto" : "atlas", Both, finalEffort);
            await AckAsync(peer, await ExpectWriteAsync(peer, "effortLevel", "high"), next);
        }
        await Assert.That(async () => await selecting).Throws<KiroSelectionException>();
        // A subsequent operation is a barrier: no buffered extra write, retry or prompt can precede it.
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/new"), """{"sessionId":"next"}""");
        await opening;
    }

    [Test]
    public async Task A_later_catalog_invalidates_a_prepared_prompt_before_enumeration()
    {
        await using var peer = new ScriptedAgent();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = await peer.ConnectAsync(new()
        {
            OnSessionUpdate = note =>
            {
                if (note.Update is ConfigOptionUpdate { ConfigOptions: [SessionConfigSelect { CurrentValue: "auto" }] })
                    changed.TrySetResult();
            }
        });
        var session = await peer.OpenAsync(client);
        await peer.AnnounceAsync("s", Options("atlas", Both, "low"));
        var selecting = session.SelectKiroModelAsync("atlas", cancellationToken: peer.Deadline);
        await AckAsync(peer, await ExpectWriteAsync(peer, "model", "atlas"), Options("atlas", Both, "low"));
        var selection = await selecting;
        var prepared = selection.PromptAsync("Must not run", peer.Deadline);
        await peer.AnnounceAsync("s", Options("auto", Both));
        await changed.Task.WaitAsync(peer.Deadline);
        await Assert.That(async () => await prepared.ToArrayAsync()).Throws<KiroSelectionException>();
        await Assert.That(selection.Confirmed.CurrentModelId).IsEqualTo("atlas");
        var latest = await session.GetKiroModelsAsync(peer.Deadline);
        await Assert.That(latest.CurrentModelId).IsEqualTo("auto");
        await Assert.That(latest.CurrentEffort).IsNull();
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/new"), """{"sessionId":"next"}""");
        await opening;
    }

    [Test]
    public async Task Effort_is_revalidated_after_model_switch_and_both_settings_are_confirmed()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        await peer.AnnounceAsync("s", Options("auto", Low));
        var selecting = session.SelectKiroModelAsync("atlas", "high", peer.Deadline);
        var model = await ExpectWriteAsync(peer, "model", "atlas");
        await AckAsync(peer, model, Options("atlas", Both, "low"));
        var effort = await ExpectWriteAsync(peer, "effortLevel", "high");
        await AckAsync(peer, effort, Options("atlas", Both, "high"));
        var selection = await selecting;
        await Assert.That(selection.RequestedModelId).IsEqualTo("atlas");
        await Assert.That(selection.RequestedEffort).IsEqualTo("high");
        await Assert.That(selection.Confirmed.CurrentModelId).IsEqualTo("atlas");
        await Assert.That(selection.Confirmed.CurrentEffort).IsEqualTo("high");
        var result = selection.PromptAsync("Ready?", peer.Deadline).SingleAsync().AsTask();
        await peer.ReplyAsync(await peer.ReceiveAsync("session/prompt"), """{"stopReason":"end_turn"}""");
        await Assert.That(await result is PromptResponse { StopReason: "end_turn" }).IsTrue();
    }
}
