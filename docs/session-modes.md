# Session modes

Choose **one** path explicitly. A standard ACP mode ID and a Kiro configuration value are independent, even when their strings match. Neither path sends a prompt, changes another setting, grants permission, retries or falls back to the other.

## Standard ACP v1

`session.Modes` is a snapshot. Inspect `AvailableModes` and pass an exact advertised `Id` to `await session.SetModeAsync(id, ct)`. The offer comes from `modes` on successful session setup, not an initialization capability. Missing, malformed or duplicate choices do not enable writes. The original setup `Modes` remains raw JSON on the applicable `session.Initial` response. Use `AcpJson.Default.SessionModeState` for typed decoding.

`SetSessionModeResponse` is an acknowledgment, **not** a reported mode. `session.Modes.CurrentModeId` changes on setup or a `current_mode_update`, never from the requested ID. A notification can arrive before or after the reply, independently of a request, or not at all. An unfamiliar current ID is observable but adds no choice. Observe `SessionUpdateReceived` for individual reports rather than polling for a change.

The reader stages matching early reports until setup succeeds. The setup reply's mode state takes precedence; absent an inline state, an early ID supplies no choices. `SessionOpened.Modes` records that snapshot. Reloaded or resumed handles share the replacement snapshot; a failed setup does not publish staged history.

The SDK serializes session operations **by rejecting overlaps**. Although ACP permits a mode change during generation, finish a same-session prompt before calling either setter. Incoming mode reports still update the session during a prompt and reach its stream. Other sessions remain independent.

## Kiro V3 selector (`Acp.Kiro`)

Inspect `session.GetKiroConfiguration().Mode`. If discovery is pending, use `await session.WaitForConfigOptionAsync("mode", ct)` with a deadline first. `await session.SetKiroModeAsync(value, ct)` requires an exact offered `Value` and sends only `session/set_config_option` for `mode`. Both the replacement catalog in the reply and the latest known catalog must confirm that value. It returns the latest selector, not a guarantee about later updates. An unavailable choice throws `NotSupportedException` before writing; an unconfirmed result throws `KiroSelectionException` without rollback. RPC errors propagate separately.
