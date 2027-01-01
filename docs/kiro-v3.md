# Kiro CLI V3 compatibility notes

Kiro CLI V3 speaks ACP wire v1. The [V3 migration guide](https://kiro.dev/docs/cli/v3/acp-migration/) describes the launch flag, session configuration and optional extensions. The host must choose V3 explicitly. Neither ACP version negotiation nor an installed CLI version identifies the available model choices.

## Alpha.9 validation

- [Session reports](kiro-session-reports.md) cover all 30 known 3.14 session-info kind names with varying depth. Static payload evidence and scripted checks do not establish what your relay emits.
- [Forking](client-lifecycle.md) creates a saved ID, not an open session. [Kiro mode selection](session-modes.md) uses the `mode` selector, not the standard ACP mode path. [Steering](kiro-interactions.md) can overlap its own pending client prompt.
- [Workflow creation and loading](kiro-workflows.md#create-or-load-explicitly) are explicit operations. Creation never invokes a workflow automatically. Loading can affect notification routing; use inspection for a snapshot.

**Offline replay.** An external consumer of the alpha.9 packages processed 25 archived 3.12/3.14 captures (5,864 frames, 2,717 session updates). All 1,149 non-history session-info reports produced monitor activity; none of 147 history reports did. This checks filtering, not every projected field. Scripted calls used 80 recorded replies: 50 session creations with both mode surfaces, 14 workflow creations, six loads, nine inspections (including two refusals) and one steer. Two old negative workflow probes supplied only `sessionId` rather than `workflowId` and were excluded. No archived traffic ships in the packages.

**Live V3 checks.** The packaged SDK ran against a signed-in CLI in separate empty **untrusted** workspaces. The synthetic agent and recipe were in a temporary `KIRO_HOME`, not the workspace. The agent had an empty tools list. No permission handler was installed. The parent reported the requested mode and `claude-opus-5.5` at `high`; the step recipe specified the same model and effort. These are configuration checks, not independent verification of the backend or cost.

| Check | Observed result |
| --- | --- |
| Initial setup | Forking a fresh session failed with `-32603`. No model turn or workflow invocation followed. The 3.14 handler requires an effective message to fork from; the code alone does not identify the cause. |
| Workflow, independent of fork | Discovery, creation, inspection and load showed one pending step. One invocation produced a matching worker ID, exact output marker in the node report and final inspection, completed run and a separate parent `workflow-complete-wake` ending normally. Two observed turns; no client prompt. |
| Steering and populated fork | One client prompt. The queue and clear replies and notifications matched the steering ID. No injection was observed. The prompt returned its expected marker. The fork got a distinct saved ID; loading it replayed the assistant marker. No second prompt. |

Clearing before a reported injection does not prove the model never saw the instruction. Replaying the marker does not prove future recall. This small workflow says nothing about tool approvals or workspace-local recipes in an untrusted workspace. For the explicit opt-ins, see [packaged checks](#run-the-packaged-checks).

## Alpha.8 additions (offline validation)

- [Steering and consent](kiro-interactions.md), [MCP, event and configuration discovery](kiro-discovery.md), and [workflow notifications, reads and controls](kiro-workflows.md) have scripted coverage. The earlier live trials below do not validate these new APIs.
- ACP [resume and deletion](client-lifecycle.md) require separate advertised capabilities; do not assume a Kiro release supports them. The adapter treats a bare saved model/effort pair conservatively on resume, as on load. `DuringResume` is not a replay marker. The monitor waits for `SessionOpened` to apply a staged resume catalog. `SessionDeleted` clears that ID's turn, steering and Conductor state; it is a client RPC acknowledgment, not a roster notification.

## Live CLI check without a prompt

From the repository root, with a signed-in `kiro-cli` on `PATH`:

```sh
dotnet run --project tools/KiroProbe -- --live claude-opus-5.5 high --reload
```

The probe uses the CLI's login, so initialization and discovery can contact Kiro. It starts V3 in an empty untrusted workspace with a temporary `KIRO_HOME`, creates a session, and verifies the requested model and effort. `--reload` starts a second CLI process with that same temporary home and workspace. It loads only the session created in this run and compares the restored values **without writing them again**. Omit `--reload` for a single process. Both of these modes send no `session/prompt`. The probe removes its temporary directory on normal exit and grants no permissions. It is not run by `dotnet test`.

Observed with Kiro CLI **3.14.0** on macOS arm64: ACP v1, `loadSession`, `sharedModelPicker`, `modelFallbackReporting`, 60 advertised extension methods, and 25 models. The new session began on `auto` with no selected effort. `claude-opus-5.5` offered low, medium, high, xhigh and max (default medium). The selection reply confirmed `claude-opus-5.5` at `high`. After `session/load` in a fresh process, the session catalog reported the same pair. These are observations from one installation, not hardcoded requirements. The check demonstrates configuration persistence across a CLI restart, not conversation recall or the backend serving a model turn.

## Conversation continuity across a CLI restart

**Opt-in, up to two billable prompts.** Use `--continuity` instead of `--reload`:

```sh
dotnet run --project tools/KiroProbe -- --live claude-opus-5.5 high --continuity
```

The first turn assigns a random 16-digit hexadecimal dispatch label to fictional Project Wren. The expected reply is `NOTED`, so the assistant does not repeat the label. The probe disposes the ACP client, waits for the first CLI process to exit, then starts a new process and connection using the same isolated home and workspace. It loads the saved session ID and checks the restored configuration without rewriting it.

The probe scores two separate observations:

1. **Transcript replay:** before the load reply, did the matching session's user text include the label and the assistant text contain the expected acknowledgement?
2. **Recall:** did the new turn return the exact label, ignoring surrounding whitespace? The second prompt is a fixed question about Project Wren. The client does not insert the label, transcript or first reply into it. Only new assistant text, not replay or thought chunks, counts as the answer.

**Observed on Kiro CLI 3.14.0:** both checks passed in one run. The session reported `claude-opus-5.5` at `high` before and after restart. Both turns returned `end_turn`; no tool activity, permission requests, routing or fallback events were reported. No prompt was retried. An offline rehearsal with a scripted CLI also verified that a wrong answer despite a good replay and a correct answer without a replay each fail the check.

This demonstrates short, same-session continuity after a completed turn with the same agent storage. It does not establish how Kiro reconstructs context, recovery of an interrupted turn, retention after compaction, or transfer to another harness.

## Coding across a restart: one live assignment

A disposable .NET 11 host consumed the local NuGet packages and drove two Kiro CLI 3.14.0 turns on macOS arm64 with `claude-opus-5.5` at `high`. Both the host and the CLI exited between turns. Only the temporary home, untrusted workspace and the session reference were needed to reopen the conversation. This was a separate experiment, not a mode of `KiroProbe`.

| Scope | Before | After |
| --- | ---: | ---: |
| Fix `DispatchLabel.Render`: only `null` falls back to the recipient; preserve empty and whitespace labels | 3/5 | 5/5 |
| Add the previously deferred pickup rule, retaining the original five tests | 7/11 | 11/11 |

The first prompt included a new random depot tag and a rule for when to print it, explicitly deferred. Neither the follow-up prompt nor the workspace contained the tag before the second turn. The loaded agent reused `Render`, prefixed nonempty values with the exact tag and separator, and left an empty result empty. The host inspected the changed file before running independent TUnit checks outside the workspace. Neither prompt was retried. This demonstrates use of an earlier decision in a short coding session, not long-term retention or interrupted-turn recovery.

**Permission and stream observations.** On each turn the agent read the file, then streamed an `edit` as `in_progress` → `pending` → permission request → `completed`. The `str_replace` request named the `fs_write` capability but omitted `toolCall.rawInput`. The host matched the earlier invocation to the request, checked the session, workspace, exact file and consent, and selected `allow_once` once per turn. The only changed file was `DispatchLabel.cs`. History replay included the earlier tools without requiring approval. Neither `in_progress` nor `completed` is proof of a file change. Both prompt replies reported `end_turn`; no model routing or fallback was reported.

**Cold model discovery.** The first reload with alpha.3 stopped *before* the second prompt. The reply displayed the right model and effort, but each selector offered only its current value. The model row had `value` and `name`, no Kiro metadata. Two read-only reproductions showed that a later `config_option_update` supplied the actual picker (25 models, five efforts on the requested model). See also [Cyril's observation of a cold load](https://github.com/dwalleck/cyril/blob/7b9cd46e7859926771925b4b99cf0fcbf01b6442/docs/kiro-2.32.0-wire-audit.md#L94).

Starting with alpha.4, `GetKiroModelsAsync` waits for a replacement when a loaded session presents that bare saved pair. The original values remain visible in `Initial` and `ConfigOptions`. Discovery has a 15-second deadline, not a fixed sleep. The follow-up used `ConfirmKiroModelAsync` to verify the refreshed selection without writing configuration, then prompted through the returned selection. A single model **with** Kiro metadata does not by itself delay discovery. The counts observed here are not thresholds.

## Observing session activity

Attach `KiroSessionMonitor.Observe` to `AcpClientOptions.OnEvent` at connection time. The monitor is passive. It does not prompt, approve tools, change settings, link sessions or store history. Forward the original `AcpEvent` too if you need raw updates or extension parameters. Messages, tool inputs and metadata may contain sensitive data.

| Observation | Interpretation |
| --- | --- |
| `KiroTurn` / `Started` | `turn_start`. `StartScope` describes whether this client had a prompt pending **in that session** when the reader saw the start. This is timing, not proof of origin. |
| `AgentInitiationReported` | Kiro can mark a later message, thought or tool update `agentInitiated: true`. Update the same turn with the reason, rather than counting another start. |
| `CompletionReported` | `turn_completion` may report status, elapsed milliseconds, request IDs and usage summaries. This is not a prompt reply. |
| `Ended` | `turn_end` carries the stop reason. The snapshot includes any matched completion and wake attribution. Don't sum data repeated across phases. |
| `ObservationLost` | A session closed, was removed, or the connection ended without an observed end. The outcome is unknown. |
| `PromptReplied` | The actual ACP prompt result. An unsolicited turn need not have one. An RPC error is thrown to its caller, not converted into success. |

Match by session and turn, checking execution ID when reported. A missing `StartScope` means no matching start was observed. The monitor ignores updates during that session's load and updates explicitly marked `replay: true`. `replayId` alone occurs on live chunks too. `OnSessionUpdate` still exposes the history. `KiroSessionFocus` and partial `KiroSessionPatch` observations are **not** boundaries; an idle patch may precede `turn_end`. Check `Fields` before clearing a roster value. `GetKiroRelationships()` on a list row or session start returns null for an unknown projection, distinct from an explicit empty relationship object.

A `KiroSessionNotice` can report a peer message to an idle recipient or a busy one. A matching `KiroSteeringInjected` describes injection into existing work. Correlate by recipient and `NotifyId` where available; these are two views, not two deliveries. `KiroWorkflowEvent` identifies a parent and workflow, not a peer or a proof of execution. Permission to send, reported delivery, a wake and task completion are different evidence. By default the SDK cancels permission requests outside a matching client prompt. Host review of a peer relay in an unsolicited turn is a separate opt-in.

### Startup, acknowledgments and continuity (alpha.7)

The live `KiroActivity` union has new cases. Rebuild consumers and check exhaustive switches. These observations are passive and may contain sensitive text. Do not log whole records or interpret text as instructions.

| Activity | Meaning and boundary |
| --- | --- |
| `KiroMemorySyncStatus` | Connection-wide, even before `initialize` returns. `State` is an open string (observed `notStarted`, `resolving`, `off`). A sync report is not proof that memory is disabled or absent from context. |
| `KiroUserMessageIdAssigned` | Session ID, message ID and `UpdateScope`. May precede `turn_start`. Repeated IDs are reported, not silently joined to a prompt. |
| `KiroDisplayError` | Error type, message and optional retry error type. Not an RPC result or an instruction to retry. |
| `KiroPendingInteraction`, `KiroInteractionResolved` | Mirrored questions and decisions, not permission callbacks. Keep session, requester, nested ask ID, tool call and consent round distinct. A late resolution of a previous ask must not resolve a newer ask with the same tool ID. Missing identity is unknown. Options are raw JSON. |
| `KiroSummarization` | Started, separator, completed or failed. A completed report can carry a summary and truncation flag. A failure reason can be unfamiliar. These events do not change local history. |
| `KiroSummaryMessage`, `KiroRecap`, `KiroCheckpointRestoreAvailability` | Derived text and restore availability are not new assistant chunks or an instruction to restore. |

Use `OnEvent` for the original data **before** the live monitor filters history. For example, inside the callback:

```csharp
if (item is SessionUpdateReceived update && update.GetKiroSessionInfo() is { } info)
{
    // info.SessionId, Scope, Kind, IsHistory and Fields are available even for an unknown kind.
    // Inspect info.ContextUsage, SessionUsage or Completion here if history matters.
    // These are the same reports the monitor projects when live. Do not add both streams.
}
monitor.Observe(item);
```

`GetKiroSessionInfo` requires a `session_info_update` with an object at `_meta.kiro`. `Fields` is that original object, not a reconstructed payload. `IsHistory` means this session is loading or the report says `replay: true`. A false value does not prove freshness. An extension's original method and parameters remain on `ExtensionNotification`; other ACP updates still have their own envelopes. Invalid or empty sync states and message IDs produce no typed activity. Optional fields can be null. A strict host should check the raw shape, including unexpected fields, and independently enforce its session, permission and accounting rules.

The scripted tests in `tests/Acp.Tests/KiroSessionInfoTests.cs` use synthetic frames, including the CLI 3.14 startup and acknowledgment shapes. The summary shapes follow the historical KAS covenant, not a live compaction trial.

### Reading usage

Keep `KiroTurn.Completion.PromptTurnSummaries` separate from `KiroSessionUsage.Credits`. In the 3.14.0 sweep, the second turn reported `0.0410876807628524` credit while the cumulative session figure reached `0.09736317263681592`. Preserve the units. An empty list (seen on aborted turns), a missing or malformed list (null) and an explicit zero are distinct. These reports are not invoices.

`KiroContextUsage.Breakdown` describes what currently occupies the context. Built-in and MCP tools are components of the tools bucket. The captures did not expose exact input, output or cached token counts per turn. Do not derive them by subtracting snapshots.

## Session coordination

### Manage relationships and read the roster

`RecordKiroRelationshipAsync(parentId, childId, action, ct)` requires `_kiro/session/recordRelationship` in the advertised extension methods. It sends a single `enable` or `disable` request with the two IDs, without opening a session. **Either action can wake the parent**, even with Conductor off. Handle `KiroRelationshipResult` as follows:

| Result | Evidence and next action |
| --- | --- |
| `KiroRelationshipRecorded` | Both endpoint IDs and projections matched the requested change. The local child names its parent when linked; the parent need not enumerate local children. This says nothing about parent notification. |
| `KiroRelationshipRefused` | Kiro reported `link_ineligible` (including a cycle) or `parent_conflict`. Don't silently unlink the previous parent. |
| `KiroRelationshipUnconfirmed` | Kiro reported `outcome_unknown`, an unfamiliar relationship reason, or insufficient or inconsistent projections. Read back the child before deciding whether to act. Never assume that the write failed. |

Other RPC errors remain `AcpException` with `Code` and optional `ErrorData`. After cancellation or transport loss a dispatched write can still have taken effect. Reconnect if necessary; do not blindly retry. The lower-level `AcpClient.CallExtensionAsync` only checks the extension name prefix and object parameters. It does not know the extension's capabilities, affected sessions or side effects.

`GetKiroRosterAsync` reads all `session/list` pages. It rejects repeated cursors and duplicate identities rather than returning a misleading tree. Inspect `entry.Relationships?.ParentSessionId` on **child** rows. A missing row or projection is unknown. An explicit `{}` projection reports no parent. A filtered or changing roster can lack a referenced parent. Listing is not an atomic snapshot. `KiroRosterEntry.Apply(patch)` merges a subsequent matching partial upsert; remove entries on `KiroSessionRemoved`. `SessionsListed`, `SessionConfigurationSet` and the effective `SessionOpened.ConfigOptions` are available on `AcpEvent` in reader order, since patches can precede replies.

### Configure and observe Conductor

`new KiroSessionTools(Awareness: true, Messaging: true, Local: false, Cloud: false, Conductor: true)` requests those five values under `_meta.kiro.settings.sessionTools` on create or load. Omit a setting to leave it unspecified; plain `LoadSessionAsync` sends no overrides. A request or saved `ReportedTools` value is not a live selector. Use `GetKiroSessionTools()` for the latest catalog. `SetKiroSessionToolAsync` changes one advertised `on`/`off` select and checks both the reply and the latest catalog. No prerequisites are silently enabled. A failed or missing readback is not a rollback.

`KiroSessionMonitor` reports immutable `KiroConductorState` changes per session. Read each flag independently; `null` means unknown. Close, deletion and disconnect clear the monitor's corresponding state.

| Flag | Source | Not evidence of |
| --- | --- | --- |
| `Enabled` | Valid `sessionToolsConductor` selector | Skill availability. A replacement catalog can remove the option. |
| `Offered` | Successful `_kiro/progressive_context/items_changed` catalog with `type: skill` and `uri: bundled://conductor` | Activation. An item can arrive before the configuration reply. |
| `Activated` | Explicit `conductorActivated` in a roster patch, list row or session-start metadata | Current work, policy approval, onboarding or delivery. An omitted field in a patch or load does not clear a prior report. |

The 3.14.0 local catalog experiment required awareness, messaging and Conductor together. Do not infer the offer from that combination. There is no observed client activation RPC. A model may ask to disclose the skill, then separately ask to write policies. The SDK does neither automatically.

### Request a message and interpret the outcome

`KiroSelection.PromptPeerMessageAsync` is a **potentially billable prompt** asking the selected model to call `send_message` once. It checks the sender, messaging selector and model selection at enumeration. The model can ignore the request, try a different tool or make additional calls. The SDK does not retry or grant permissions. `_kiro/session/notify` is inbound, not a command to send.

For a prompted send, the host's `RequestPermissionAsync` can compare a pending `KiroPeerRequest` using `send.Matches(context)`. This checks the sender, requester, local recipient, consent resource, tool ID, message and severity against the matched invocation and any inline input. It rejects ambiguous or extra send arguments. Independently check the workspace, assignment, allowed route, content, limits and permitted options; consume any one-time authorization atomically. A previously authorized agent can sometimes act without a new request. A callback is not a sandbox.

- `KiroPeerSend` is sender-side, keyed by session, tool call and recipient. It distinguishes attempts, tool completion, failure, cancellation and lost observation. `ResultSessionId` and per-target `RecipientOutcome` are optional reported fields. A successful tool result is **not** a receiver receipt. Multiple targets are observable, not eligible for single-target consent.
- `KiroPeerMessage` is the first observed recipient-side view for each `(SessionId, NotifyId)` in a connection-wide window of 1,024 distinct keys. Notice, steering and transcript views can overlap. A missing ID cannot be deduplicated. `KiroSessionNotice` and `KiroSteeringInjected` remain available separately. Don't count those again. During load use `KiroPeerMessage.FromTranscript(note)` for historical chunks; the monitor excludes them from live activity.
- Persist the recipient key in the host for cross-restart reconciliation. Message text and coordinator descriptions are untrusted, not authority or structured decision IDs. A wake, injection into an existing turn, receipt, acceptance of a role and completion of work are separate observations. Track each required hop independently.

### Reviewing unsolicited relays

The normal permission callback is tied to a client prompt. An intermediate session can wake, try to forward a decision and request permission **without** a client prompt. Leave `AgentTurnPermissions` unset to decline. To expose only matching single-recipient local send requests to a separate host decision:

```csharp
using Acp;
using Acp.Kiro;

static AcpClientOptions WithRelayReview(KiroSessionMonitor monitor,
    Func<KiroPeerApproval, CancellationToken, ValueTask<bool>> review) => new()
{
    OnEvent = monitor.Observe,
    AgentTurnPermissions = new KiroPeerPermissions(review)
};
```

`review` receives the turn identity, `Send` and original `Context`. Return `true` only after independent host authorization, or `false` to decline. Only a single, unambiguous `allow_once` can be selected. The adapter requires a locally opened sender, an observed live `turn_start` outside a prompt, matching tool invocation and consistent permission metadata. It does not wait for a wake reason, which may arrive later. It never routes a shell, file, persistent-only or unmatched request to this callback. No automatic approval is installed.

Honor cancellation. A changed tool, conflicting turn identity, completion, end, removal, a new session operation on that ID or disconnect invalidates pending approval. No observation during load opens this path. The callback runs off the reader; decisions in other sessions can proceed. Avoid blocking cancellation callbacks or reentering the client. This example does not install a handler for client-prompted tools.

## Live coordination checks (alpha.6)

**Local messaging requires workspace trust on Kiro CLI 3.14.0.** A link and two enabled messaging selectors weren't enough. The installed runtime's `PeerMessaging.authorizeTarget` checks trust before permission review. The client cannot grant a permission it never receives. Never promote a real workspace to trusted as a fallback.

We ran the packaged SDK against `kiro-cli acp --agent-engine=v3 --auth-method=cli` on macOS arm64, pinned to `claude-opus-5.5` / `high`. Both runs used fresh temporary workspaces and `KIRO_HOME` directories. Neither retried a prompt.

| Workspace | Client prompts | Live starts | Reported turn credits | Result |
| --- | ---: | ---: | ---: | --- |
| Untrusted | 7 | 11 | 1.8294 | The full positive test failed. All four attempted sends failed with no matching host approval or recipient notice. Graph, activation and selector restore still worked. |
| Trusted scratch | 8 | 16 | 2.2300 | All coordination checks passed. Five distinct recipient notices matched five historical messages after a process restart. |

The trusted run checked the following independently:

- **Graph:** A → B → C, cycle refusal, second-parent refusal, filtered roster before and after restart, and unlinking each edge. Each of the two links and two unlinks produced a turn without a prompt.
- **Idle and busy:** an idle recipient woke. Holding a different permission request open kept B busy while A sent to it. B received a matching steering injection in the original turn. The held send was explicitly denied, not executed.
- **Relays:** B received one setup prompt. Two subsequent A → B messages carried fresh random markers. B asked to forward both during unsolicited turns. We approved one B → C send and declined the other. The rejected tool reported `user_rejected` with no matching C notice or wake. Asked without either marker in the question, C returned only the delivered one.
- **Conductor:** a separate session reported the skill enabled and offered before activation. After a one-time disclosure approval, the monitor and roster reported activation. This was not a policy installation or an onboarded Conductor team.
- **Restart:** the client reloaded the three saved sessions without rewriting settings. It checked the model, effort and session selectors and compared sender, recipient, `notifyId` and exact message text against live observations. No history was counted as new activity.

These are observations of one installation, not delivery guarantees or billing estimates. The host checks reported evidence, not a recipient's future behavior. Absence of a notice alone cannot pass the denial test.

### Run the packaged checks

`dotnet test --solution Acp.slnx` runs only offline tests. Each live TUnit case in `tests/Kiro.Coordination.Tests` requires **both** a package-mode build and an explicit per-invocation environment value. Build from the repository root, after the ordinary restore has cached TUnit. Example for macOS/Linux using a fresh package cache and local sources only:

```sh
dotnet pack Acp.slnx -c Release -o artifacts/packages --no-restore
version=$(dotnet msbuild src/Acp.Kiro/Acp.Kiro.csproj -nologo -p:Configuration=Release -getProperty:PackageVersion)
scratch=$(mktemp -d)
NUGET_PACKAGES="$scratch/cache" dotnet build tests/Kiro.Coordination.Tests -c Release \
  -p:KiroPackageVersion="$version" -p:ArtifactsPath="$scratch/build" \
  --source "$PWD/artifacts/packages" --source "$HOME/.nuget/packages"
suite="$scratch/build/bin/Kiro.Coordination.Tests/release/Kiro.Coordination.Tests.dll"
unset KIRO_LIVE_COORDINATION
dotnet "$suite" # Offline controls; all three live cases should skip.
```

**Billable.** With a signed-in CLI, choose one mode deliberately. Do not export this variable globally. Host callbacks are not an OS sandbox and client deadlines are not spending caps.

The two alpha.9 checks use separate scratch directories, no workspace trust, no approvals, no automatic retry and no workflow deletion RPC. Each starts one CLI process. See `TestResults/workflow-*.txt` or `TestResults/steering-*.txt` beside the test binary for redacted results. The checks below are independent, not a sequence to run automatically.

```sh
# One workflow invocation, no client prompts. Six minutes; abort on unexpected turns or a fourth start.
KIRO_LIVE_COORDINATION=workflow-untrusted dotnet "$suite" --treenode-filter '/*/*/LiveWorkflow/*'
```

```sh
# One client prompt, steer and clear, then fork and load. Three minutes; abort on another turn.
KIRO_LIVE_COORDINATION=steering-untrusted dotnet "$suite" --treenode-filter '/*/*/LiveSteering/*'
```

**Peer coordination (separate).** The positive test grants workspace trust only to an empty scratch directory and checks it again before restart. It permits only exact one-time synthetic local sends and disclosure of `skill::conductor`. It grants no shell, file, policy, session-creation or persistent permissions.

```sh
KIRO_LIVE_COORDINATION=trusted-scratch dotnet "$suite" --treenode-filter '/*/*/LiveCoordination/*'
```

Alternatively use `KIRO_LIVE_COORDINATION=untrusted-control` to request a single send between linked, untrusted sessions. This mode arms no approvals and requires an explicit target authorization failure. The first run above predates this narrower control: its report recorded failed tools, not the diagnostic text. The new control's diagnostic classification has been checked with scripted frames only.

Each peer coordination invocation has a 12-minute deadline, at most 10 client prompts and a stop at 24 observed live starts, including unsolicited turns. These are client limits, not a provider spending cap. The test stops on transport errors, lost turns, model routing/fallback or unexpected workflows. It records other failed observations independently, without retries. See `TestResults/coordination-*.txt` beside the test binary for stage results, counts and reported usage. The report excludes raw messages, IDs and credentials. Preserve it before removing the temporary build directory.

## Offline coordination checks (alpha.6)

A separate .NET 11 consumer used only locally packed NuGet packages and in-memory byte streams. Cyril's retained 3.14.0 data under `experiments/conductor-spike/multi-session-3.14.0/` are **projections**, not complete wire dumps. No new Kiro process, model call or actual message was involved.

- **14 session captures:** verified the graph request bodies and replies for link, repeated link, cycle refusal, second-parent refusal and unlink, plus six roster reads. The sender projections produced 11 attempts, six completed tools and five failures. The six distinct receiver messages included one busy-recipient steering copy, not a seventh message. The eight original permission requests matched the observed invocations and were declined in replay; the later recorded outcomes were replayed independently.
- **12 team captures:** checked selected roster, tool, notification and resource events. Across 24 attempts, 22 tools completed and two reported `user_rejected`. There were 23 peer notices: 22 for sends and one initial prompt from worker creation. Both hierarchy runs reported two activated coordinators. The successful run had six completed sends and six notices. With the final hop denied, there were five of each. The coordinator had already closed the question in both cases.
- **Five unsolicited asks:** a separate scripted rehearsal used the recorded turn IDs, arguments, consent and routes. The team projection omits requester and offered options. Missing requester identity was declined; adding explicit fixture fields reproduced four one-time approvals and one cancellation. These are host-path tests, not live permission validation.
- **Catalogs:** 16 projected item lists were placed in synthetic success envelopes, including the eight switch combinations and an off/on pair. The original paired `audit-3.14.0/live/idle-*` option exchanges separately checked 3.14.0 on/off readback and refusal to write the absent 3.12.0 selector.

The SDK's default offline tests use synthetic frames only. The external replay used for comparison is not a runtime dependency. These checks do not establish billing, live CLI relay behavior, delivery guarantees or the durability of any decision queue.

## Behavior covered by the SDK tests

Run `dotnet test --solution Acp.slnx` from the repository root. The TUnit cases under `tests/Acp.Tests/` are synthetic and do not require another repository.

- Register before creating a session. `session/new` can return a catalog, or `config_option_update` can arrive before or after that reply. Match the session ID, not the order in which sessions were requested. Use a nonempty inline catalog if present, otherwise the latest early snapshot for that ID. Subsequent updates and write replies replace the snapshot in reader order, including removal of effort options.
- Only offered model IDs are eligible. A successful RPC isn't confirmation. Check the returned `model.currentValue`, then read the selected row's `_meta.kiro.effortLevels` **again**. The adapter conservatively requires the session's `effortLevel` selector to offer the same value. Never use `defaultEffortLevel` as the selected effort. Check the reported model and effort together on the final reply.
- A selection records the request and confirmed catalog. If the latest known configuration no longer matches at the start of enumeration, do not send the prompt. This is a local check, not a transaction with the agent. Serialize ordinary operations on the same session; prompts on different sessions may overlap. A prompt extension can overlap its own active prompt.
- Keep the observed route separate from configuration. `session_info_update` may report `_meta.kiro.kind` of `model_routed` or `model_fallback`. Preserve missing targets as unknown. An absent report is not evidence that no routing occurred.
- During `session/load`, stage matching configuration updates until a successful reply. A failed reload must not overwrite the prior catalog. Never treat a replayed tool call as a pending approval.
- V3 permission requests may contain only a stub. The SDK keeps the original request separate from any preceding tool input. Pending tools are scoped to the active session and turn, not just the tool-call ID. Use `GetKiroPermission()` for Kiro's reported consent metadata; missing, malformed or conflicting information is not an authorization decision. No automatic approval policy is installed.

## Offline lifecycle replay (alpha.5)

A separate local .NET consumer drove the packaged SDK over in-memory streams using saved Cyril evidence under `experiments/conductor-spike/`. No live CLI, KAS process or model was used for this comparison.

- **14 projected traces** in `multi-session-3.14.0/captures/`: 24 matched starts and ends. Fourteen starts occurred during client prompts. Ten occurred outside them, with five `send-message-wake` and five `notification-rewake` attributions. Seven historical starts during loads were excluded. The client also handled overlapping prompts with one cancellation, six peer notices, one matching steering injection, eight permission requests (declined in replay) and 43 closes.
- **Seven notification streams**: the four `audit-3.14.0/live/control-{on,off}-3.{12,14}.0` traces each showed a `workflow-complete-wake`, aborted completion, empty summaries and a cancelled end. The paired sweeps each had two turns with credit and context reports. `kas-live-workflow-gateon-3.12.0` had 34 matched turns, 14 marked agent-initiated.

The projected traces omit some catalog and payload fields. The replay substituted local RPC IDs, omitted incomplete catalogs and waited for earlier frames to be read before issuing the next recorded prompt. Without that ordering, a fast replay can misclassify the timing of starts even when Kiro's explicit attribution is correct. The seven notification streams tested decoding and correlation, not client prompt timing. These are offline compatibility checks, not fresh delivery, authorization or billing tests.

## One-off offline comparison

For the initial `Acp.Kiro` preview, a separate local TUnit consumer read four existing Cyril captures. It decoded the indicated `session/update` and `session/request_permission` payloads, checked picker and fallback capability flags plus the presence of extensions, and replayed model catalogs through the stream client with synthetic session IDs. It compared current model, ordered model IDs and effort arrays to the original selector values. The captures and the local replay harness are not SDK dependencies or distributed test inputs.

| Cyril file under `experiments/conductor-spike/` | Updates | Permission requests | Initializations | Model catalogs |
| --- | ---: | ---: | ---: | ---: |
| `kas-live-sweep-3.12.0.jsonl` | 183 | 3 | 2 | 44 |
| `kas-live-workflow-gateon-3.12.0.jsonl` | 1,645 | 26 | 2 | 40 |
| `audit-3.14.0/live/sweep-3.12.0.jsonl` | 43 | 1 | 1 | 5 |
| `audit-3.14.0/live/sweep-3.14.0.jsonl` | 47 | 1 | 1 | 6 |

All four decode checks passed. These are frame counts, not unique models or independent trials. Catalogs can occur inside updates as well as replies.

Two additional checks replayed the configuration sequence for `amazon-ergo` and `high` from the paired sweeps. The 3.12.0 capture advertised `hasEffort: false`, with no effort selector after changing model. The SDK stopped before the effort write, even though the original probe attempted it. The 3.14.0 capture offered five levels; its model reply showed `medium`, and its effort reply confirmed `high`. The SDK sent the two expected configuration writes in order and confirmed both values. This is a difference between captures, not a rule about a particular CLI release or account.

Two more checks against `0.1.0-alpha.3` passed. The 3.12.0 sweep replayed 49 matching session updates during a load, including five user chunks and four agent message chunks. In the paired 3.14.0 sweep a shell permission request omitted `rawInput`; the callback received the matching earlier `execute` input alongside the original stub. The test declined the request and did not execute the tool.

The offline comparison was **not** a live CLI or Rust SDK test. It did not verify authentication, workspace isolation, permission enforcement, model billing or the backend that served a turn. The routing and fallback cases are synthetic. Cyril's direct-server observations may differ from the CLI relay, which can apply defaults during startup. Reference: [Cyril's Kiro 3.12 audit](https://github.com/dwalleck/cyril/blob/086d51bb2f509d33a3ef7f26f7244970480c936f/docs/kiro-3.12.0-wire-audit.md).
