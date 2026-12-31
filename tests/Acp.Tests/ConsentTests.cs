using System.Text.Json;
using Acp.Kiro;
using Acp.Protocol;

namespace Acp.Tests;

public class ConsentTests
{
    static RequestPermissionRequest Request(string fields) => new()
    {
        SessionId = "s", ToolCall = new() { ToolCallId = "call" }, Options = [],
        Meta = JsonElement.Parse("{\"kiro\":" + fields + "}")
    };

    [Test]
    public async Task Requester_attribution_and_reported_scopes_preserve_unknowns_without_becoming_decisions()
    {
        var request = Request("""
            {"askId":"ask","askKind":"future","consentRound":2,"toolId":"run_command","agentManagesTrust":false,
             "requester":{"sessionId":"worker","rootSessionId":"root","launchingSessionId":"launcher",
               "workflow":{"workflowId":"flow","workflowName":"Review","type":"custom","nodeId":"node",
                 "nodePath":["first","node"],"branchId":"branch","iteration":3}},
             "consent":{"capability":"shell","resource":"tool","askType":"implicit","triggeringResource":"tool arg",
               "scopes":["session","launching-session","future"],"scope":"session","source":"reported",
               "persistableConsent":false,"persistableConsentReason":"reason","extra":{"n":1}}}
            """);
        await Assert.That(request.GetKiroPermission() is
        {
            AskId: "ask", AskKind: "future", ConsentRound: 2, AgentManagesTrust: false, SendMessage: null,
            RequesterSessionId: "worker", RequesterRootSessionId: "root", RequesterLaunchingSessionId: "launcher",
            RequesterWorkflow: { WorkflowId: "flow", WorkflowName: "Review", Type: "custom", NodeId: "node",
                NodePath: ["first", "node"], BranchId: "branch", Iteration: 3 },
            Consent: { Capability: "shell", TriggeringResource: "tool arg", Scopes: ["session", "launching-session", "future"],
                Scope: "session", Source: "reported", PersistableConsent: false, PersistableConsentReason: "reason" }
        }).IsTrue();
        await Assert.That(request.Meta!.Value.GetProperty("kiro").GetProperty("consent").GetProperty("extra")
            .GetProperty("n").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task No_coercion_partial_scope_list_or_fallback_to_nested_mirror_metadata()
    {
        var request = Request("""
            {"askId":" ","askKind":false,"consentRound":-1,"agentManagesTrust":"true",
             "_meta":{"kiro":{"askId":"mirror","askKind":"tool_call_approval","consentRound":1}},
             "requester":{"workflow":{"iteration":0.25,"nodePath":[null]}},
             "consent":{"scopes":["session",false],"persistableConsent":"false"}}
            """);
        await Assert.That(request.GetKiroPermission() is { AskId: null, AskKind: null, ConsentRound: null,
            AgentManagesTrust: null, RequesterWorkflow: { Iteration: null, NodePath: null },
            Consent: { Scopes: null, PersistableConsent: null } }).IsTrue();
        await Assert.That(Request("""{"consent":{"scopes":[]},"consentRound":0}""").GetKiroPermission()
            is { Consent.Scopes: [], ConsentRound: 0 }).IsTrue();
        await Assert.That(Request("""{"consent":{"scopes":["session"," "]},"consentRound":"1"}""").GetKiroPermission()
            is { Consent.Scopes: null, ConsentRound: null }).IsTrue();
        await Assert.That(Request("""{"consent":{},"consentRound":2147483648}""").GetKiroPermission()
            is { Consent.Scopes: null, ConsentRound: null }).IsTrue();
        await Assert.That(Request("null").GetKiroPermission()).IsNull();
    }

    [Test]
    public async Task Only_a_live_matching_reverse_request_can_reach_peer_review_not_stale_or_copied_mirrors()
    {
        const string ask = """
            {"jsonrpc":"2.0","id":7,"method":"session/request_permission","params":{"sessionId":"s","toolCall":{"toolCallId":"call"},
              "options":[{"optionId":"persistent","name":"Always","kind":"allow_always"},{"optionId":"once","name":"Once","kind":"allow_once"}],
              "_meta":{"kiro":{"askId":"current","askKind":"tool_call_approval","consentRound":2,"toolId":"send_message",
                "requester":{"sessionId":"s"},"sendMessage":{"recipient":{"sessionId":"target","location":"local"},"message":"note"},
                "consent":{"capability":"sessions","resource":"message/local/target","scopes":["session","workspace","user"]}}}}}
            """;
        await using var peer = new ScriptedAgent();
        var events = new List<KiroActivity>();
        var reviewed = new List<KiroPermission?>();
        await using var client = await peer.ConnectAsync(new()
        {
            OnEvent = new KiroSessionMonitor(events.Add).Observe,
            AgentTurnPermissions = new KiroPeerPermissions((approval, _) =>
            {
                reviewed.Add(approval.Context.Request.GetKiroPermission());
                return ValueTask.FromResult(approval.Send == new KiroPeerRequest("s", "target", "note"));
            })
        });
        await peer.OpenAsync(client);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"turn_start","turnId":"turn"}}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"call","title":"Send Message","status":"pending","rawInput":{"sessionId":"target","message":"note"}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"pending_interaction","toolCallId":"call","consentRound":2,"copy":true,"_meta":{"kiro":{"askId":"current"}}}}}}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"interaction_resolved","toolCallId":"call","consentRound":1,"selectedOption":"persistent","_meta":{"kiro":{"askId":"old"}}}}}}}""");
        foreach (var invalid in new[] { ask.Replace("tool_call_approval", "unknown"), ask.Replace("message/local/target", "message/local/other"),
            ask.Replace("\"askId\":", "\"replay\":true,\"askId\":"), ask.Replace("allow_once", "reject_once") })
        {
            await peer.SendAsync(invalid.ReplaceLineEndings(""));
            var reply = await peer.ReceiveAsync();
            await Assert.That(reply.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()).IsEqualTo("cancelled");
        }
        await peer.SendAsync(ask.ReplaceLineEndings(""));
        var answer = await peer.ReceiveAsync();
        await Assert.That(answer.GetProperty("id").GetInt32()).IsEqualTo(7);
        var outcome = answer.GetProperty("result").GetProperty("outcome");
        await Assert.That(outcome.GetProperty("optionId").GetString()).IsEqualTo("once");
        await Assert.That(outcome.TryGetProperty("_meta", out _)).IsFalse();
        await peer.OpenAsync(client, "fence");
        await Assert.That(reviewed is [{ AskId: "current", AskKind: "tool_call_approval", ConsentRound: 2,
            Consent.Scopes: ["session", "workspace", "user"], SendMessage.RecipientSessionId: "target" }]).IsTrue();
        await Assert.That(events is [SessionOpened, KiroTurn, KiroPeerSend,
            KiroPendingInteraction { Interaction: { AskId: "current", Copy: true, ConsentRound: 2 } },
            KiroInteractionResolved { Interaction: { AskId: "old", ConsentRound: 1 } }, SessionOpened]).IsTrue();
    }
}
