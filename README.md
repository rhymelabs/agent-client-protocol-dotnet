# Agent Client Protocol for .NET

Connect a .NET application to a coding agent, stream its replies and decide when to grant tool permissions. This is an independent [Agent Client Protocol v1](https://agentclientprotocol.com/protocol/v1/overview) client from Rhyme Labs, not an official ACP SDK.

## Install

With the .NET 11 SDK, run this in a `net11.0` project to install the prerelease client and its contracts:

```sh
dotnet package add RhymeLabs.Acp --version 0.1.0-alpha.10
```

For [Kiro CLI V3](#kiro-cli-v3), substitute `RhymeLabs.Acp.Kiro` in that command. For just the wire types, use `RhymeLabs.Acp.Protocol`. You only need one direct package reference. The C# 15 examples use `Acp`, `Acp.Protocol` and `Acp.Kiro` because the package prefix does not change the assembly names or namespaces.

If the version is not yet on NuGet.org, [build it locally](#try-it-offline) and add `--source /absolute/path/to/artifacts/packages` to the install command.

## Choose a package

- **RhymeLabs.Acp.Protocol** — contracts generated from a pinned subset of the upstream v1 schema, with source-generated `System.Text.Json` metadata.
- **RhymeLabs.Acp** — a client over two streams. List, create, fork, load, resume, close and delete sessions where supported, stream concurrent prompts in different sessions, change configuration, handle permissions and observe notifications. No runtime dependencies outside `RhymeLabs.Acp.Protocol` and .NET.
- **RhymeLabs.Acp.Kiro** — optional Kiro CLI V3 extensions for model selection, permissions, routing, [turn monitoring and usage](#observe-kiro-between-prompts), [session relationships, peer messages and Conductor](#coordinate-kiro-sessions). References `RhymeLabs.Acp`; no additional runtime dependencies.

## Drive an agent

The caller launches and owns the process, drains its stderr, and supplies the agent's stdout for reading and stdin for writing. Use dedicated UTF-8 streams that support asynchronous cancellation. The client does not close the streams or kill the process.

```csharp
using Acp;
using Acp.Protocol;

static async Task AskAsync(Stream fromAgent, Stream toAgent, string workspace, CancellationToken ct)
{
    await using var client = await AcpClient.ConnectAsync(fromAgent, toAgent, cancellationToken: ct);
    var session = await client.CreateSessionAsync(Path.GetFullPath(workspace), ct);
    await foreach (var item in session.PromptAsync("Explain this workspace.", ct))
    {
        switch (item)
        {
            case SessionNotification { Update: AgentMessageChunk { Content: TextContent text } }:
                Console.Write(text.Text);
                break;
            case PromptResponse response:
                Console.WriteLine($"\nStop reason: {response.StopReason}");
                break;
        }
    }
}
```

`PromptEvent` is a C# 15 union of `SessionNotification` and `PromptResponse`. A successful enumeration yields the agent's actual stop reason after earlier updates for that session. A broken pipe is an exception, not a completed turn. The client never retries a prompt.

- Set `AcpClientOptions.OnEvent` before connecting. It receives ordered `AcpEvent` observations for **all** sessions, including before `session/new` returns, between prompts and during `session/load`. `OnSessionUpdate` receives just the session updates. Both run synchronously on the reader: enqueue work, don't block, throw or re-enter. Don't append the same update twice.
- `RequestPermissionAsync` handles requests during a client prompt. Return an offered option ID or `null` to cancel. No handler, unknown choices and requests without a matching pending prompt default to `cancelled`. Agent-initiated turns have a [separate opt-in](docs/kiro-v3.md#reviewing-unsolicited-relays). Decisions run off the reader, serially per session; other sessions can ask concurrently. Honor cancellation: a new update for the tool, cancellation or a terminal reply invalidates an outstanding decision. Agent-side permissions and sandboxing remain the host's responsibility.
- Use trusted local transports. Each incoming UTF-8 JSON frame must end with LF or CRLF and fit within `AcpClientOptions.MaxIncomingFrameBytes` (8 MiB by default, excluding the terminator). A framing error ends the connection. Overflow of a prompt's 256-update buffer or the connection's 64 outstanding host decisions fails the connection rather than silently dropping data. Unknown notifications reach `OnEvent` as `ExtensionNotification`; unsupported inbound requests get JSON-RPC `-32601`.

## Work with multiple sessions

Start one ordinary operation per session ID at a time. A [prompt extension](docs/kiro-interactions.md#send-a-user-instruction-during-a-prompt) can run alongside its active prompt. Different sessions can prompt, configure, load or close concurrently. Only one `CreateSessionAsync` can be pending because the agent assigns the ID. If advertised, `await client.ListSessionsAsync(cancellationToken: ct)` reads one page without opening anything. Pass `page.NextCursor` as `cursor` until it is null.

A prompt starts on enumeration. Cancelling or breaking out early sends `session/cancel` for that session if still pending. The client allows three seconds for the terminal reply before giving up the connection. The other sessions can continue during that wait. A failed drain, interrupted write, cancellation of a dispatched non-prompt request or broken transport can end **all** pending operations. Cancellation does not roll back effects.

`await session.CloseAsync(ct)` requires advertised `session/close`. Cancel and drain a pending client prompt first. A successful close invalidates every handle for that ID, including configuration waits, without closing other sessions. A later load gives you a new handle. Closing is not deletion and may interrupt work the agent started itself.

`client.ResumeSessionAsync(id, cwd, ct)` opens a saved session **without requesting history** if `sessionCapabilities.resume` is advertised. `client.DeleteSessionAsync(id, ct)` requires `sessionCapabilities.delete` and a session not open on this connection. It never closes one for you. See [stream limits and saved sessions](docs/client-lifecycle.md) for failure and cancellation semantics.

`await session.ForkAsync(cwd, ct)` requires `sessionCapabilities.fork` (unstable ACP v1). It returns a separate saved ID without opening it. [Session modes](docs/session-modes.md) are scoped to open sessions: standard `SetModeAsync` checks `session.Modes.AvailableModes`; `SetKiroModeAsync` instead checks Kiro's `mode` configuration selector and verifies readback.

## Reopen a session

Save `session.Id` and the absolute working directory in the host. On a new connection to the same agent, check `client.Agent.AgentCapabilities?.LoadSession == true`. Then call `await client.LoadSessionAsync(savedId, workspace, ct)` or supply a replay callback:

```csharp
using Acp;
using Acp.Protocol;

static async Task<AcpSession> ReopenAsync(AcpClient client, string savedId, string workspace, CancellationToken ct)
{
    int messages = 0;
    var session = await client.LoadSessionAsync(savedId, workspace, note =>
    {
        if (note.Update is UserMessageChunk or AgentMessageChunk) messages++;
    }, ct);
    Console.WriteLine($"Replayed {messages} message chunks.");
    return session;
}
```

The callback runs on the reader, in wire order, for updates matching that ID during `session/load`. These can include configuration and other non-message updates. `OnSessionUpdate` still sees all updates; don't append the same history twice. A failed load can deliver partial history, so wait for success before committing it. The SDK never falls back to `session/new` or resends an old prompt.

**Updating from a local alpha.9 build:** Replace any `Acp.*` or `Acp` package references with the corresponding `RhymeLabs.*` IDs. Alpha.10 changes packaging and documentation, not the SDK API.

**Earlier changes in alpha.9:** `AcpEvent` and `KiroActivity` add `SessionForked` (not `SessionOpened`). `KiroActivity` also adds eight [session reports](docs/kiro-session-reports.md). Review exhaustive switches. No new agent operation is automatic.

**Earlier changes in alpha.8:** Rebuild consumers and check exhaustive switches. `session.Initial` is a `SessionStart` union of `NewSessionResponse`, `LoadSessionResponse` and `ResumeSessionResponse`. Use `session.Id` in all three cases. `UpdateScope` adds `DuringResume`, `AcpEvent` and `KiroActivity` add `SessionDeleted`, and `KiroActivity` also adds queued and cleared steering reports. See [alpha.7 additions](docs/kiro-v3.md#startup-acknowledgments-and-continuity-alpha7) if upgrading from alpha.6.

**Permission callbacks:** Use `context.Request` for the original `RequestPermissionRequest`. `context.Invocation` is an optional snapshot from earlier `tool_call` and `tool_call_update` notifications for the same turn, session and tool-call ID. It never comes from a history replay. Kiro clients can read `context.Request.GetKiroPermission()` for reported tool and consent fields. Treat reported fields as untrusted and raw inputs as potentially sensitive. Neither a display title nor a prior invocation grants permission.

## Kiro CLI V3

**Kiro V3** is the integration target. **ACP wire v1** is the protocol negotiated during `initialize`, not the Kiro generation. Follow [Kiro's V3 migration guide](https://kiro.dev/docs/cli/v3/acp-migration/). There is no Kiro V2 compatibility path. For a recent CLI with workspace-trust support, the host's launch command is:

```sh
kiro-cli acp --agent-engine=v3 --workspace-trust=untrusted
```

Reference `RhymeLabs.Acp.Kiro` and import `Acp.Kiro` alongside `Acp` and `Acp.Protocol`. These extensions use the same session and permission callback as the generic client. Discovery and configuration do not send prompts.

```csharp
using Acp;
using Acp.Kiro;
using Acp.Protocol;

static async Task AskKiroAsync(AcpSession session, string modelId, string? effort, string prompt, CancellationToken ct)
{
    var models = await session.GetKiroModelsAsync(ct);
    foreach (var model in models.Models)
        Console.WriteLine($"{model.Id}: {string.Join(", ", model.EffortLevels)}");

    var selection = await session.SelectKiroModelAsync(modelId, effort, ct);
    Console.WriteLine($"Confirmed: {selection.Confirmed.CurrentModelId} / {selection.Confirmed.CurrentEffort}");
    await foreach (var item in selection.PromptAsync(prompt, ct))
    {
        switch (item)
        {
            case SessionNotification n when n.GetKiroModelEvent() is KiroModelFallback fallback:
                Console.WriteLine($"Fallback: {fallback.From} -> {fallback.To ?? "unknown"}");
                break;
            case SessionNotification { Update: AgentMessageChunk { Content: TextContent text } }:
                Console.Write(text.Text);
                break;
            case PromptResponse response:
                Console.WriteLine($"\nStop reason: {response.StopReason}");
                break;
        }
    }
}
```

`client.Agent.GetKiroCapabilities()` reads advertised picker, fallback-reporting and extension support. `session.Initial` is the original reply; `session.ConfigOptions` is the latest snapshot known to the reader. A loaded session can initially show just the saved model and effort, not the available choices. Discovery waits up to 15 seconds for the picker, including a [late update after load](docs/kiro-v3.md#coding-across-a-restart-one-live-assignment).

To resume **without changing settings**, use `var selection = await session.ConfirmKiroModelAsync(modelId, effort, ct)` instead of `SelectKiroModelAsync`. Confirmation checks both current values and advertised support. Use `selection.PromptAsync` for the follow-up so a later change is checked again before sending. Neither discovery nor confirmation writes configuration.

Selection uses `session/set_config_option` for `model`, then `effortLevel` if requested. The refreshed model metadata **and** the effort selector must offer the requested level. An unsupported choice or inconsistent readback raises `KiroSelectionException`; missing or malformed catalog data can raise a decoding or data error. No retries or rollback: if effort fails, the model may already have changed. Re-read the catalog before deciding what to do next.

`selection.PromptAsync` checks the latest reported configuration at enumeration time; plain `session.PromptAsync` does not. Neither can lock the remote settings or prove which backend served a turn. `GetKiroModelEvent()` distinguishes a reported route from a fallback without rewriting the configured selection. A V3 `turn_end` notification is not the prompt reply. See [live and offline compatibility checks](docs/kiro-v3.md). The CLI probe's `--reload` mode verifies settings across a restart without prompting. The separate `--continuity` mode verifies transcript replay and recall with two potentially billable prompts.

## Observe Kiro between prompts

A prompt stream alone won't show a wake in another session. Attach one `KiroSessionMonitor` per connection. This example hands off to a queue so a UI or persistence layer can process observations away from the protocol reader.

```csharp
using System.Threading.Channels;
using Acp;
using Acp.Kiro;

static async Task<(AcpClient Client, ChannelReader<KiroActivity> Events)> ConnectMonitoredAsync(
    Stream fromAgent, Stream toAgent, CancellationToken ct)
{
    var feed = Channel.CreateUnbounded<KiroActivity>(new UnboundedChannelOptions { SingleWriter = true });
    var monitor = new KiroSessionMonitor(item =>
    {
        feed.Writer.TryWrite(item);
        if (item is ConnectionEnded) feed.Writer.TryComplete();
    });
    var client = await AcpClient.ConnectAsync(fromAgent, toAgent, new() { OnEvent = monitor.Observe }, ct);
    return (client, feed.Reader);
}
```

Drain `Events.ReadAllAsync()` concurrently with using the client; dispose the client to end observation. This example uses an unbounded queue for a short run. Choose an explicit overflow policy for a long-running host. Check `ConnectionEnded.Error` for transport failure.

`KiroTurn` snapshots distinguish a start outside a prompt from Kiro's explicit, sometimes later, `AgentInitiatedReason`. `Completion.PromptTurnSummaries` reports amounts for the turn; `KiroSessionUsage` reports session totals; `KiroContextUsage` describes context occupancy, **not** per-turn token consumption. See [how to interpret lifecycle events](docs/kiro-v3.md#observing-session-activity).

Alpha.7 also reports [startup, acknowledgments, interaction mirrors and summarization](docs/kiro-v3.md#startup-acknowledgments-and-continuity-alpha7). For historical or unrecognized session-info reports, use `SessionUpdateReceived.GetKiroSessionInfo()` on the original `OnEvent` stream. The live monitor intentionally skips replay.

## Coordinate Kiro sessions

**Links are client requests. Sends are model tool calls.** Both can trigger additional, potentially billable turns. Attach the monitor before changing a link. Reading the roster does not load or prompt sessions.

**Workspace trust matters.** In Kiro CLI 3.14.0 the untrusted launch shown above allowed linking and Conductor activation but blocked local peer sends before approval, even with messaging enabled. Don't automatically trust a project to make delivery work. The [opt-in live test](docs/kiro-v3.md#live-coordination-checks-alpha6) uses a new empty directory, never the repository.

```csharp
using Acp;
using Acp.Kiro;

static async Task<KiroRelationshipResult> LinkAsync(AcpClient client, string parentId, string childId,
    CancellationToken ct)
{
    var result = await client.RecordKiroRelationshipAsync(parentId, childId, KiroRelationshipAction.Enable, ct);
    if (result is KiroRelationshipUnconfirmed)
    {
        var roster = await client.GetKiroRosterAsync(cancellationToken: ct);
        var child = roster.GetValueOrDefault(childId);
        Console.WriteLine(child?.Relationships is { } links
            ? $"Observed parent: {links.ParentSessionId ?? "none"}" : "Parent unknown");
    }
    return result; // A later observation does not rewrite the original RPC outcome.
}
```

Use `Disable` to unlink. Neither operation silently reparents, loads, prompts or retries. Reconcile an interrupted write against the saved child row, reconnecting if necessary. A recorded link does not authorize messaging.

- **Tools:** `CreateKiroSessionAsync` and `LoadKiroSessionAsync` take sparse `KiroSessionTools` settings. Read `session.GetKiroSessionTools()` to see the actual selectors. `await session.SetKiroSessionToolAsync(KiroSessionTool.Conductor, true, ct)` checks the offer and readback; it does not activate a skill.
- **Conductor:** consume `KiroConductorState` changes or call `monitor.GetConductorState(session.Id)`. `Enabled`, `Offered` and `Activated` are independent, nullable observations. Activation does not prove policy approval or onboarding.
- **Peer send:** construct `var send = new KiroPeerRequest(sender.Id, recipientId, message);` and enumerate `selection.PromptPeerMessageAsync(send, ct)` using the sender's confirmed `KiroSelection`. This prompts the model, not a direct delivery API. `send.Matches(context)` checks the reported invocation and permission request; it is not an approval policy.
- **Evidence:** `KiroPeerSend` reports sender attempts and results per target. `KiroPeerMessage` reports receiver evidence, deduplicated by recipient and notification ID when available. A successful prompt, approved tool or closed coordinator question is not proof that the last recipient received or acted on a decision.

See [the coordination guide and evidence](docs/kiro-v3.md#session-coordination) for the permission boundary, replay behavior and limits.

## Discover Kiro capabilities and observe work

- [Steering and consent](docs/kiro-interactions.md): send or clear user instructions during a prompt, distinguish queueing from injection, and inspect requester attribution without granting permission.
- [Read-only discovery](docs/kiro-discovery.md): inspect session configuration, MCP status, resource catalogs and event sources. An inventory is not a subscription.
- [Workflows](docs/kiro-workflows.md): list, inspect, create from a recipe path, load a run, or observe node and run events. Creation is separate from invocation. Explicit invoke, pause, resume, cancel and node retry operations can cause billable activity. No control runs automatically.

## Contracts

`schema/v1` contains the unchanged [schema-v1.39.1 release](https://github.com/agentclientprotocol/agent-client-protocol/releases/tag/schema-v1.39.1). Run `dotnet run --project tools/Generate` to refresh `src/Acp.Protocol/Contracts.g.cs` from these local inputs. Normal builds do not run the generator or download schemas. Review the generated diff and run the tests when changing versions. Source and checksums: [third-party notices](THIRD-PARTY-NOTICES.md).

Use `AcpJson.Default` for serialization. Session updates, content blocks, configuration options, and permission outcomes use C# unions. Tagged unions select cases using the ACP discriminator, not the apparent object shape. Unknown tags have explicit cases; extension members are available through `Extra` and `_meta` through `Meta`. Nested types not yet projected remain `JsonElement` values. This is not a validating or byte-preserving proxy: optional null properties may be omitted on serialization. A method constant does not imply that the client implements it.

## Try it offline

From the repository root with the .NET 11 SDK:

```sh
dotnet test --solution Acp.slnx
dotnet run --project tools/Generate -- --check
dotnet pack Acp.slnx -c Release -o artifacts/packages
```

After the ordinary restore, `dotnet run --project tools/VerifyPackages` [verifies the three local packages offline](docs/verify-packages.md) with a fresh feed, cache and consumer. The [NuGet Trusted Publishing workflow](docs/publishing.md) runs this verifier and publishes its output without repacking.

The default TUnit suite uses a scripted peer over byte streams. It sends hand-written JSON, not the SDK's own serialized replies. No agent, Rust toolchain, authentication, or model calls are required. Package restore may use the network.

[Report a problem](https://github.com/rhymelabs/agent-client-protocol-dotnet/issues) · [Apache-2.0 license](LICENSE)
