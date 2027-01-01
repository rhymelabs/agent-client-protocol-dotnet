using System.Text.Json;
using Acp.Kiro;

namespace Acp.Tests;

public class SessionReportsTests
{
    const string Queued = """{"kind":"queued","activeSessionId":"other","messageId":"m"}""";
    const string Hook = """{"kind":"hook_update","hook":{"output":{"result":{"isSystemMessage":true,"output":"note"}},"extra":42}}""";
    const string Inclusion = """{"kind":"steering_inclusion","steeringDocuments":["a","b","a"],"agentSubtaskId":"sub","messageId":"m"}""";
    const string Index = """{"kind":"session_index_update","phase":"future"}""";
    const string Network = """{"kind":"network_configuration","networkConfiguration":{"networkAccess":"future","customDomains":[],"vpcConnection":{"appliesTo":"session"}}}""";
    const string Repositories = """{"kind":"repositories_update","repositories":[{"providerType":"new","name":"sample","extra":2}]}""";
    const string Suggestions = """{"kind":"suggested_prompts","prompts":["Follow up","Next"]}""";
    const string Timing = """{"kind":"turn_timing","turnId":"t","executionId":"e","ttft":{"executionId":"e","turnId":"t","promptReceivedAt":0,"modelRequestSentAt":1.5,"firstTokenReceivedAt":2,"firstChunkEmittedAt":4}}""";

    static Task Info(ScriptedAgent peer, string fields, string session = "s") => peer.SendAsync(
        """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"SID","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":FIELDS}}}}"""
            .Replace("SID", session).Replace("FIELDS", fields));

    readonly List<KiroActivity> events = [];
    readonly List<KiroSessionInfo> reports = [];

    AcpClientOptions Observe()
    {
        var monitor = new KiroSessionMonitor(events.Add);
        return new()
        {
            OnEvent = item =>
            {
                if (item is SessionUpdateReceived update && update.GetKiroSessionInfo() is { } info) reports.Add(info);
                monitor.Observe(item);
            }
        };
    }

    [Test]
    public async Task Queue_hook_and_inclusion_do_not_start_turns_send_requests_or_enter_the_steering_queue()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(Observe());
        await Info(peer, Queued);
        await Info(peer, Hook);
        await Info(peer, Inclusion);
        await Info(peer, """{"kind":"steering_inclusion","steeringDocuments":[]}""");
        await Info(peer, """{"kind":"steering_injected","messageId":"m"}""");
        await peer.OpenAsync(client); // The next outbound frame must be session/new.
        await Assert.That(events is [KiroSessionQueued { SessionId: "s", ActiveSessionId: "other" },
            KiroHookUpdate { SessionId: "s", IsSystemMessage: true, ResultOutput: "note" } hook,
            KiroSteeringInclusion { SteeringDocuments: ["a", "b", "a"], AgentSubtaskId: "sub" },
            KiroSteeringInclusion { SteeringDocuments: [], AgentSubtaskId: null },
            KiroSteeringInjected { MatchedQueue: false }, SessionOpened] && hook.Hook.GetProperty("extra").GetInt32() == 42).IsTrue();
    }

    [Test]
    public async Task Index_counts_distinguish_missing_from_zero_and_reject_malformed_phases()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(Observe());
        await Info(peer, Index);
        await Info(peer, """{"kind":"session_index_update","phase":{},"indexed":null,"total":"opaque","extra":false}""");
        await Info(peer, """{"kind":"session_index_update","phase":"progress","indexed":0,"total":7}""");
        await Info(peer, """{"kind":"model_routed","to":"next"}""");
        await peer.OpenAsync(client);
        await Assert.That(events is [KiroSessionIndexUpdate { SessionId: "s", Phase: "future", Indexed: null, Total: null },
            KiroSessionIndexUpdate { Indexed: 0, Total: 7 }, KiroModelEvent, SessionOpened]).IsTrue();
        await Assert.That(reports[1].Fields.GetProperty("extra").ValueKind).IsEqualTo(JsonValueKind.False);
    }

    [Test]
    public async Task Invalid_envelopes_and_unsupported_kinds_remain_raw_and_nested_hook_values_are_not_coerced()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(Observe());
        await Info(peer, """{"kind":"queued"}""");
        await Info(peer, """{"kind":"queued","activeSessionId":0}""");
        await Info(peer, """{"kind":"queued","activeSessionId":" "}""");
        await Info(peer, """{"kind":"hook_update","hook":[]}""");
        await Info(peer, """{"kind":"steering_inclusion","steeringDocuments":["a",null]}""");
        await Info(peer, """{"kind":"steering_inclusion","steeringDocuments":"a"}""");
        foreach (var kind in new[] { "network_configuration", "repositories_update", "suggested_prompts", "turn_timing", "unknown_kind" })
            await Info(peer, $$"""{"kind":"{{kind}}","activeSessionId":"s","extra":[1]}""");
        await Info(peer, """{"kind":"hook_update","hook":{"output":{"result":{"isSystemMessage":"true","output":4}}}}""");
        await Info(peer, """{"kind":"hook_update","hook":{"output":{"result":{"isSystemMessage":false}}}}""");
        await peer.OpenAsync(client);
        await Assert.That(events is [KiroHookUpdate { IsSystemMessage: null, ResultOutput: null },
            KiroHookUpdate { IsSystemMessage: false, ResultOutput: null }, SessionOpened]).IsTrue();
        await Assert.That(reports.Count).IsEqualTo(13);
        await Assert.That(reports[0].Fields.TryGetProperty("activeSessionId", out _)).IsFalse();
        await Assert.That(reports[1].Fields.GetProperty("activeSessionId").ValueKind).IsEqualTo(JsonValueKind.Number);
        await Assert.That(reports[4].Fields.GetProperty("steeringDocuments")[1].ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(reports.Skip(6).Take(5).All(r => r.Fields.GetProperty("extra")[0].GetInt32() == 1)).IsTrue();
    }

    [Test]
    public async Task Network_bindings_and_suggestions_are_typed_but_do_not_cause_access_or_prompting()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(Observe());
        await Info(peer, Network);
        await Info(peer, Repositories, "other");
        await Info(peer, Repositories.Replace("}]", "},{}]"));
        await Info(peer, Suggestions.Replace("\"Next\"", "null"));
        await Info(peer, Suggestions);
        await Info(peer, """{"kind":"hook_update","agentSubtaskId":"sub","hook":{"hookId":"h","operationId":"o","actionType":"runCommand","output":{"result":{"exitCode":1}}}}""");
        await peer.OpenAsync(client, "fence");
        await Assert.That(events is [KiroNetworkConfiguration { SessionId: "s", NetworkAccess: "future", CustomDomains: [] } network,
            KiroRepositoriesUpdate { SessionId: "other", Repositories: [{ ProviderType: "new", Name: "sample" } repository] },
            KiroSuggestedPrompts { Prompts: ["Follow up", "Next"] },
            KiroHookUpdate { AgentSubtaskId: "sub", HookId: "h", OperationId: "o", ActionType: "runCommand", ExitCode: 1 },
            SessionOpened] && network.VpcConnection.GetProperty("appliesTo").GetString() == "session" &&
            repository.Fields.GetProperty("extra").GetInt32() == 2).IsTrue();
    }

    [Test]
    public async Task Timing_corrections_keep_identity_and_do_not_start_or_complete_turns()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(Observe());
        await Info(peer, Timing);
        await Info(peer, Timing.Replace("\"ttft\":{", "\"ttft\":{\"agentOutput\":{\"complete\":false},"));
        await Info(peer, Timing.Replace("\"t\",\"executionId\"", "\"x\",\"executionId\""));
        await Info(peer, Timing.Replace("\"e\",\"ttft\"", "\"x\",\"ttft\""));
        await Info(peer, Timing.Replace("1.5", "5"));
        await Info(peer, Timing.Replace("At\":4", "At\":1e999"));
        await peer.OpenAsync(client, "fence");
        await Assert.That(events is [KiroTurnTiming { SessionId: "s", ExecutionId: "e", TurnId: "t", PromptReceivedAt: 0,
            ModelRequestSentAt: 1.5, FirstTokenReceivedAt: 2, FirstChunkEmittedAt: 4 }, KiroTurnTiming correction,
            SessionOpened] && !correction.Ttft.GetProperty("agentOutput").GetProperty("complete").GetBoolean()).IsTrue();
        await Assert.That(reports.Count).IsEqualTo(6);
    }

    [Test]
    public async Task History_is_visible_only_on_the_raw_stream_and_load_scope_is_session_local()
    {
        await using var peer = new ScriptedAgent();
        await using var client = await peer.ConnectAsync(Observe(), loadSession: true);
        var loading = client.LoadSessionAsync("s", Environment.CurrentDirectory, peer.Deadline);
        var load = await peer.ReceiveAsync("session/load");
        string[] samples = [Queued, Hook, Inclusion, Index, Network, Repositories, Suggestions, Timing];
        foreach (var sample in samples) await Info(peer, sample);
        await Info(peer, Hook, "other");
        await peer.ReplyAsync(load, "{}");
        await loading;
        foreach (var sample in samples) await Info(peer, sample.Insert(1, "\"replay\":true,"));
        await Info(peer, Queued.Insert(1, "\"copy\":true,\"replayId\":\"live\","));
        await peer.OpenAsync(client, "fence");
        await Assert.That(reports.Count(r => r.IsHistory)).IsEqualTo(2 * samples.Length);
        await Assert.That(reports[1].Fields.GetProperty("hook").GetProperty("extra").GetInt32()).IsEqualTo(42);
        await Assert.That(events is [KiroHookUpdate { SessionId: "other" }, SessionOpened,
            KiroSessionQueued { SessionId: "s" }, SessionOpened]).IsTrue();
    }
}
