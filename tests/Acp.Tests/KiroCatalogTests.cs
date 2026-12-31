using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class KiroCatalogTests
{
    // Kiro 3.14.0 can reply to session/load with just the two saved values, then
    // announce the model's actual effort support in a separate replacement catalog.
    const string SavedPair = """
        [{"type":"select","id":"model","name":"Model","currentValue":"atlas","options":[{"value":"atlas","name":"Atlas"}]},
         {"type":"select","id":"effortLevel","name":"Effort","currentValue":"high","options":[{"value":"high","name":"High"}]}]
        """;

    const string FullPair = """
        [{"type":"select","id":"model","name":"Model","currentValue":"atlas","options":[
            {"value":"atlas","name":"Atlas","_meta":{"kiro":{"hasEffort":true,"effortLevels":["high"]}}}]},
         {"type":"select","id":"effortLevel","name":"Effort","currentValue":"high","options":[{"value":"high","name":"High"}]}]
        """;

    static async Task<AcpSession> LoadAsync(ScriptedAgent peer, AcpClient client, string options)
    {
        var loading = client.LoadSessionAsync("s", Environment.CurrentDirectory, peer.Deadline);
        var request = await peer.ReceiveAsync("session/load");
        await peer.ReplyAsync(request, $$"""{"configOptions":{{options.ReplaceLineEndings("")}}}""");
        return await loading;
    }

    [Test]
    public async Task Load_exposes_saved_values_but_discovery_waits_for_the_matching_sessions_model_metadata()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(loadSession: true);
        var session = await LoadAsync(peer, client, SavedPair);
        await Assert.That(session.ConfigOptions is [SessionConfigSelect { CurrentValue: "atlas" },
            SessionConfigSelect { CurrentValue: "high" }]).IsTrue();
        var discovery = session.GetKiroModelsAsync(peer.Deadline);
        await Assert.That(discovery.IsCompleted).IsFalse();
        string catalog = FullPair.ReplaceLineEndings("");
        await peer.AnnounceAsync("other", catalog.Replace("atlas", "foreign"));
        await peer.AnnounceAsync("s", catalog);
        var discovered = await discovery;
        await Assert.That(discovered.Models is [{ Id: "atlas", EffortLevels: ["high"] }]).IsTrue();
    }

    [Test]
    public async Task Resume_also_waits_for_the_picker_before_confirming_a_saved_pair()
    {
        await using var peer = new ScriptedAgent();
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, cancellationToken: peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"resume":{}}}}""");
        await using var client = await connecting;
        var resuming = client.ResumeSessionAsync("s", Environment.CurrentDirectory, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/resume"),
            $$"""{"configOptions":{{SavedPair.ReplaceLineEndings("")}}}""");
        var session = await resuming;
        var confirmation = session.ConfirmKiroModelAsync("atlas", "high", peer.Deadline);
        await Assert.That(confirmation.IsCompleted).IsFalse();
        await peer.AnnounceAsync("s", FullPair.ReplaceLineEndings(""));
        await Assert.That((await confirmation).Confirmed.CurrentEffort).IsEqualTo("high");
        await peer.OpenAsync(client, "fence");
    }

    [Test]
    public async Task Confirmation_of_a_loaded_selection_neither_rewrites_settings_nor_accepts_an_unoffered_effort()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(loadSession: true);
        var session = await LoadAsync(peer, client, FullPair);
        await Assert.That(async () => await session.ConfirmKiroModelAsync("atlas", "low", peer.Deadline))
            .Throws<KiroSelectionException>();
        var selection = await session.ConfirmKiroModelAsync("atlas", "high", peer.Deadline);
        var turn = selection.PromptAsync("Continue", peer.Deadline).SingleAsync().AsTask();
        await peer.ReplyAsync(await peer.ReceiveAsync("session/prompt"), """{"stopReason":"end_turn"}""");
        await Assert.That(await turn is PromptResponse { StopReason: "end_turn" }).IsTrue();
    }

    [Test]
    public async Task A_saved_pair_without_a_refresh_cannot_authorize_a_prompt()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(loadSession: true);
        var session = await LoadAsync(peer, client, SavedPair);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
        var waiting = session.ConfirmKiroModelAsync("atlas", "high", stop.Token);
        await stop.CancelAsync();
        await Assert.That(async () => await waiting).Throws<OperationCanceledException>();

        // An explicit lack of support is definitive, even with both saved values still displayed.
        await peer.AnnounceAsync("s", FullPair.ReplaceLineEndings("").Replace("true", "false"));
        await Assert.That(async () => await session.ConfirmKiroModelAsync("atlas", "high", peer.Deadline))
            .Throws<KiroSelectionException>();
        await peer.OpenAsync(client, "next");
    }

    [Test]
    public async Task Grouped_models_keep_valid_peers_when_one_effort_block_is_malformed()
    {
        const string json = """
            [{"type":"select","name":"Model","id":"model","currentValue":"a","options":[
              {"group":"group","name":"Group","options":[
                {"name":"A","value":"a","_meta":{"kiro":{"effortLevels":["high"],"defaultEffortLevel":"low"}}},
                {"name":"B","value":"b","_meta":{"kiro":{"hasEffort":true,"effortLevels":["medium",42]}}},
                {"name":"C","value":"c","_meta":{"kiro":{"hasEffort":false}}}]}]}]
            """;
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        await peer.AnnounceAsync("s", json.ReplaceLineEndings(""));
        var catalog = await session.GetKiroModelsAsync(peer.Deadline);
        await Assert.That(catalog.Models is [
            { Id: "a", EffortLevels: ["high"], DefaultEffort: null },
            { Id: "b", EffortLevels: [] }, { Id: "c", EffortLevels: [] }]).IsTrue();
    }

    [Test]
    public async Task Waiting_for_a_late_catalog_ends_on_disconnect()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        var waiting = session.GetKiroModelsAsync(peer.Deadline);
        peer.Disconnect();
        await Assert.That(async () => await waiting).Throws<IOException>();
    }

    [Test]
    public async Task Cancelling_discovery_does_not_cancel_or_consume_another_waiter()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var session = await peer.OpenAsync(client);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
        var one = session.GetKiroModelsAsync(stop.Token);
        var two = session.GetKiroModelsAsync(peer.Deadline);
        await stop.CancelAsync();
        await Assert.That(async () => await one).Throws<OperationCanceledException>();
        await peer.AnnounceAsync("s", """[{"type":"select","name":"Model","id":"model","currentValue":"auto","options":[]}]""");
        await Assert.That((await two).CurrentModelId).IsEqualTo("auto");
    }

    // The relay may announce the catalog on either side of session/new. Only the ID
    // in the reply establishes which early notification belonged to this session.
    [Test]
    [Arguments("early")]
    [Arguments("inline")]
    [Arguments("late")]
    public async Task Discovery_uses_this_sessions_catalog_and_not_the_default_effort(string timing)
    {
        const string options = """
            [{"type":"select","name":"Model","id":"model","currentValue":"atlas","options":[
              {"name":"Automatic","value":"auto"},
              {"name":"Atlas","value":"atlas","_meta":{"kiro":{"hasEffort":true,"effortLevels":["low","high"],"defaultEffortLevel":"low"}}}]},
             {"type":"select","name":"Effort","id":"effortLevel","currentValue":"high","options":[]}]
            """;
        string catalog = options.ReplaceLineEndings("");
        const string other = """[{"type":"select","name":"Model","id":"model","currentValue":"other","options":[]}]""";
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync();
        var opening = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        var request = await peer.ReceiveAsync("session/new");
        if (timing == "early") await peer.AnnounceAsync("s", catalog);
        await peer.AnnounceAsync("other", other);
        await peer.ReplyAsync(request, timing == "inline"
            ? $$"""{"sessionId":"s","configOptions":{{catalog}}}""" : """{"sessionId":"s"}""");
        var session = await opening;
        var discovery = session.GetKiroModelsAsync(peer.Deadline);
        if (timing == "late")
        {
            await peer.AnnounceAsync("other", other);
            await peer.AnnounceAsync("s", catalog);
        }
        var models = await discovery;
        await Assert.That(models.CurrentModelId).IsEqualTo("atlas");
        await Assert.That(models.CurrentEffort).IsEqualTo("high");
        await Assert.That(models.Models.Count).IsEqualTo(2);
        var atlas = models.Models.Single(model => model.Id == "atlas");
        await Assert.That(atlas.Name).IsEqualTo("Atlas");
        await Assert.That(atlas.DefaultEffort).IsEqualTo("low");
        await Assert.That(atlas.EffortLevels.SequenceEqual(["low", "high"])).IsTrue();
        await Assert.That(models.Models[0].EffortLevels).IsEmpty();
    }
}
