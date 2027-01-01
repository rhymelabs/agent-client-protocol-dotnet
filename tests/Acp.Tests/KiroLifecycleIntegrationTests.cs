using Acp.Kiro;

namespace Acp.Tests;

public class KiroLifecycleIntegrationTests
{
    static async Task<AcpClient> ConnectAsync(ScriptedAgent peer, KiroSessionMonitor monitor)
    {
        var connecting = AcpClient.ConnectAsync(peer.Input, peer.Output, new() { OnEvent = monitor.Observe }, peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("initialize"),
            """{"protocolVersion":1,"agentCapabilities":{"sessionCapabilities":{"resume":{},"delete":{}}}}""");
        return await connecting;
    }

    [Test]
    public async Task A_failed_resume_does_not_publish_staged_conductor_settings()
    {
        await using var peer = new ScriptedAgent();
        var changes = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(changes.Add);
        await using var client = await ConnectAsync(peer, monitor);
        var session = await peer.OpenAsync(client, "s");
        var resuming = client.ResumeSessionAsync("s", Environment.CurrentDirectory, peer.Deadline);
        var request = await peer.ReceiveAsync("session/resume");
        await peer.AnnounceAsync("s", """[{"id":"sessionToolsConductor","name":"Conductor","type":"select","currentValue":"on","options":[{"name":"On","value":"on"}]}]""");
        var id = request.GetProperty("id").GetInt64();
        await peer.SendAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32000,"message":"busy"}}""");
        await Assert.That(async () => await resuming).Throws<AcpException>();
        await Assert.That(session.GetKiroSessionTools().Conductor).IsNull();
        await Assert.That(monitor.GetConductorState("s").Enabled).IsNull();
        await Assert.That(changes is [SessionOpened]).IsTrue();
    }

    [Test]
    public async Task Deletion_forgets_only_the_deleted_sessions_steering_and_roster_state()
    {
        await using var peer = new ScriptedAgent();
        var changes = new List<KiroActivity>();
        var monitor = new KiroSessionMonitor(changes.Add);
        await using var client = await ConnectAsync(peer, monitor);
        await peer.SendAsync("""{"jsonrpc":"2.0","method":"_kiro/sessions/changed","params":{"upserted":[{"sessionId":"s","conductorActivated":true},{"sessionId":"other","conductorActivated":true}]}}""");
        const string queued = """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":{"sessionUpdate":"session_info_update","_meta":{"kiro":{"kind":"steering_queued","messageId":"m"}}}}}""";
        await peer.SendAsync(queued);
        var deleting = client.DeleteSessionAsync("s", peer.Deadline);
        await peer.ReplyAsync(await peer.ReceiveAsync("session/delete"), "{}");
        await deleting;
        await peer.OpenAsync(client, "s");
        await peer.SendAsync(queued.Replace("steering_queued", "steering_injected"));
        await peer.OpenAsync(client, "fence");
        await Assert.That(changes.Any(item => item is KiroConductorState { SessionId: "s", Activated: true })).IsTrue();
        await Assert.That(monitor.GetConductorState("other").Activated).IsTrue();
        await Assert.That(monitor.GetConductorState("s").Activated).IsNull();
        await Assert.That(changes.Any(item => item is KiroSteeringInjected { SessionId: "s", MatchedQueue: false })).IsTrue();
    }
}
