# Kiro steering and permission observations

## Steering

Attach one `KiroSessionMonitor` per connection via `AcpClientOptions.OnEvent`. Its `KiroActivity` reports distinguish three session-info updates:

- `KiroSteeringQueued` reports a `MessageId` and optional `Content`. Queueing can precede a turn. It does not mean the agent consumed the text.
- `KiroSteeringInjected` reports the injection's own `Content`. `MatchedQueue` means the same `(SessionId, MessageId)` was last seen queued. An injection without a usable message ID cannot match. The monitor never substitutes the queued text, a notice body, or a notification ID for missing fields.
- `KiroSteeringCleared.MessageIds` preserves the reported list. `MatchedQueuedMessageIds` and `MatchedInjectedMessageIds` distinguish previously queued and already injected entries, counting each match once. A clear can arrive after `turn_end`; it does not prove cancellation or undo an injection. Unknown IDs remain in `MessageIds`. An empty array removes nothing.

Correlation uses exact IDs, not text, position, ID prefixes or prompt timing. The monitor keeps the last phase for up to 1,024 recent distinct keys on the connection, not message bodies. A clear retires the listed keys. Successful close, acknowledged deletion, session removal and disconnect discard the corresponding state. An unmatched observation is not proof that a previous phase never happened. During `session/load` for the same session, or with `replay: true`, reports neither emit live activity nor update matches. A `replayId` alone does not indicate history. Inspect `SessionUpdateReceived.GetKiroSessionInfo()?.Fields` for history, malformed IDs or lists, and unknown fields.

A busy recipient may receive both a `KiroSessionNotice` and an injection with `Sender == "peer"`. Their text can differ. Count the corresponding `KiroPeerMessage` once, not the notice and injection as additional deliveries. Peer deduplication uses `(SessionId, NotifyId)` separately from steering correlation. Without a notification ID, deduplication isn't possible. `NotificationSeverity` is a top-level field; `NotificationKind`, `NotificationStatus`, `BufferOnly`, `Sender`, `CallerSessionId` and `NotifyId` come from the nested notification. Direct steering can look like a notification. Neither text nor severity identifies a peer or authorizes an action.

These observations send no RPCs. There is no typed `_session/steer` or `_session/steer/clear` operation: the generic extension transport correlates RPC IDs but does not validate an open session handle. Do not automatically resubmit queued text as a prompt.

## Permission requests and mirrors

For a real `session/request_permission` callback, use `context.Request.GetKiroPermission()`. `AskId`, `AskKind` and `ConsentRound` are metadata on **that request**. They are not the RPC ID, `context.Request.ToolCall.ToolCallId`, or a replacement for `context.Invocation`. Keep the request session distinct from `RequesterSessionId`, `RequesterRootSessionId`, `RequesterLaunchingSessionId` and `RequesterWorkflow`. These fields report attribution, not authority.

`Consent.Scopes` preserves scope names in order, including unfamiliar names. A missing or malformed array gives `null`; `[]` is explicitly empty. The optional singular `Scope`, `Source`, `PersistableConsent`, `PersistableConsentReason` and request-level `AgentManagesTrust` are reports, not policy. No field selects an option, persists consent or changes trust. Inspect `context.Request.Meta` for unprojected data. Treat all text and paths as untrusted and potentially sensitive.

`KiroPendingInteraction` and `KiroInteractionResolved` are display-only mirrors. Their nested ask metadata can describe a copy, an older round or a different requester. A matching tool ID alone is insufficient. Neither mirror starts or answers a permission callback. Review only an actual, still-live request against host policy, the exact invocation and the offered options. The default refusal outside a matching prompt and the separate opt-in, allow-once-only peer review are unchanged.
