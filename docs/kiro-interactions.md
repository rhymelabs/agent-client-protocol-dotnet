# Kiro steering and permission observations

## Steering

Attach one `KiroSessionMonitor` per connection via `AcpClientOptions.OnEvent`. Its `KiroActivity` reports distinguish three session-info updates:

- `KiroSteeringQueued` reports a `MessageId` and optional `Content`. Queueing can precede a turn. It does not mean the agent consumed the text.
- `KiroSteeringInjected` reports the injection's own `Content`. `MatchedQueue` means the same `(SessionId, MessageId)` was last seen queued. An injection without a usable message ID cannot match. The monitor never substitutes the queued text, a notice body, or a notification ID for missing fields.
- `KiroSteeringCleared.MessageIds` preserves the reported list. `MatchedQueuedMessageIds` and `MatchedInjectedMessageIds` distinguish previously queued and already injected entries, counting each match once. A clear can arrive after `turn_end`; it does not prove cancellation or undo an injection. Unknown IDs remain in `MessageIds`. An empty array removes nothing.

Correlation uses exact IDs, not text, position, ID prefixes or prompt timing. The monitor keeps the last phase for up to 1,024 recent distinct keys on the connection, not message bodies. A clear retires the listed keys. Successful close, acknowledged deletion, session removal and disconnect discard the corresponding state. An unmatched observation is not proof that a previous phase never happened. During `session/load` for the same session, or with `replay: true`, reports neither emit live activity nor update matches. A `replayId` alone does not indicate history. Inspect `SessionUpdateReceived.GetKiroSessionInfo()?.Fields` for history, malformed IDs or lists, and unknown fields.

A busy recipient may receive both a `KiroSessionNotice` and an injection with `Sender == "peer"`. Their text can differ. Count the corresponding `KiroPeerMessage` once, not the notice and injection as additional deliveries. Peer deduplication uses `(SessionId, NotifyId)` separately from steering correlation. Without a notification ID, deduplication isn't possible. `NotificationSeverity` is a top-level field; `NotificationKind`, `NotificationStatus`, `BufferOnly`, `Sender`, `CallerSessionId` and `NotifyId` come from the nested notification. Direct steering can look like a notification. Neither text nor severity identifies a peer or authorizes an action.

## Send a user instruction during a prompt

The monitor sends no RPCs. To steer **explicitly**, keep draining `PromptAsync` and call from a separate host task, never from an observer callback. Use a trusted user instruction and check budget and scope first. Steering can change what the agent does, be persisted, and affect spend.

```csharp
var result = await session.SteerKiroAsync(message, ct);
// Match result.MessageId against this session's reports; they can arrive before the reply.
```

`_session/steer` sends `sessionId` and `message` only. The helper rejects blank text and reserved `[notification/` envelopes. `Queued` can be false with a `Dropped` reason such as `epoch_changed`. A positive reply is not proof of injection, delivery or compliance. If the user separately asks to clear **all outstanding steering for this session**, `await session.ClearKiroSteeringAsync(ct)` sends `_session/steer/clear` with just `sessionId`. Inspect `Cleared` and `MessageIds`. This is not a selective undo, prompt cancellation or removal of previously consumed content.

Both use `session.CallPromptExtensionAsync`, which requires a matching open handle, exactly one matching `sessionId`, and a dispatched, uncancelled client prompt. Idle sessions, agent-initiated work and history replay are not targets. The SDK rechecks the original prompt at write time. Only one control per session can be pending. A late reply delays new operations on that session but does not delay the prompt reply. These local checks cannot bind a remote turn: the wire request has no turn ID.

Unlike `_kiro/workflow/*`, `_session/steer` worked without an `extensionMethods` entry in a 3.12 capture. The [alpha.9 live check](kiro-v3.md#alpha9-validation) exercised both operations on V3. These helpers are opt-in without an advertisement check. Unsupported calls can return `AcpException`; malformed or conflicting replies raise `InvalidDataException`. Cancelling after dispatch ends the connection, not the remote operation. Never automatically retry, resend as a prompt, or interpret a missing reply as refusal.

## Permission requests and mirrors

For a real `session/request_permission` callback, use `context.Request.GetKiroPermission()`. `AskId`, `AskKind` and `ConsentRound` are metadata on **that request**. They are not the RPC ID, `context.Request.ToolCall.ToolCallId`, or a replacement for `context.Invocation`. Keep the request session distinct from `RequesterSessionId`, `RequesterRootSessionId`, `RequesterLaunchingSessionId` and `RequesterWorkflow`. These fields report attribution, not authority.

`Consent.Scopes` preserves scope names in order, including unfamiliar names. A missing or malformed array gives `null`; `[]` is explicitly empty. The optional singular `Scope`, `Source`, `PersistableConsent`, `PersistableConsentReason` and request-level `AgentManagesTrust` are reports, not policy. No field selects an option, persists consent or changes trust. Inspect `context.Request.Meta` for unprojected data. Treat all text and paths as untrusted and potentially sensitive.

`KiroPendingInteraction` and `KiroInteractionResolved` are display-only mirrors. Their nested ask metadata can describe a copy, an older round or a different requester. A matching tool ID alone is insufficient. Neither mirror starts or answers a permission callback. Review only an actual, still-live request against host policy, the exact invocation and the offered options. The default refusal outside a matching prompt and the separate opt-in, allow-once-only peer review are unchanged.
