# Kiro session reports (alpha.9)

The 3.14.0 session-info inventory lists 30 `_meta.kiro.kind` values on `session_info_update`. This is a vocabulary check, not a claim that a particular agent emits all 30. Alpha.8 interpreted 22 (20 cases in `KiroSessionMonitor` plus two in `GetKiroModelEvent`). Alpha.9 adds eight more. All 30 now have a named interpretation for at least one supported shape, not necessarily every field or variant. Rebuild consumers and review exhaustive `KiroActivity` switches. Extension notifications are not counted.

| Coverage | Kinds | Count |
| --- | --- | ---: |
| Existing turn and usage reports | `turn_start`, `turn_completion`, `turn_end`, `context_usage`, `session_usage` | 5 |
| Existing session and interaction reports | `focus_update`, `user_message_id_assigned`, `display_error`, `pending_interaction`, `interaction_resolved` | 5 |
| Existing continuity reports | `summarization_started`, `summarization_separator`, `summarization_completed`, `summarization_failed`, `summary_message`, `recap`, `checkpoint_restore_availability` | 7 |
| Existing steering and model reports | `steering_queued`, `steering_injected`, `steering_cleared`, `model_routed`, `model_fallback` | 5 |
| New queue, hook and indexing reports | `queued`, `hook_update`, `steering_inclusion`, `session_index_update` | 4 |
| New environment, suggestion and profiling reports | `network_configuration`, `repositories_update`, `suggested_prompts`, `turn_timing` | 4 |

## Evidence and limits

The eight additions use static evidence from CLI 3.14.0's V3 agent emitters and synthetic tests. Historical declarations and captures support some shapes. The [alpha.9 live checks](kiro-v3.md#alpha9-validation) were not coverage tests for these eight kinds. The kind list alone does not establish field names or types.

| Activity | What the monitor reports |
| --- | --- |
| `KiroSessionQueued` | `queued` with a nonblank string `activeSessionId`. Keep that ID distinct from the reporting `SessionId`. Neither a turn start nor a steering message. |
| `KiroHookUpdate` | `hook_update` with an object `hook`. Includes optional hook, operation and subtask IDs, name, status, action type, and command result fields `ExitCode`, `IsSystemMessage` and `ResultOutput`. `Hook` retains the object. This is untrusted telemetry, not a callback, permission, or trusted system instruction. |
| `KiroSteeringInclusion` | `steering_inclusion` with `steeringDocuments` (also seen as a string array in a 3.12 capture) and optional `agentSubtaskId`. The monitor accepts an empty list or nonblank strings in order, including duplicates. It never opens documents or changes the steering queue. |
| `KiroSessionIndexUpdate` | An open `Phase` string with optional nonnegative `Indexed` and `Total`. These can describe the same pass across multiple sessions. Do not add them or infer completion. |
| `KiroNetworkConfiguration` | `networkConfiguration` object with optional `NetworkAccess`, `CustomDomains` and raw `VpcConnection`. Not proof that a network policy is enforced. |
| `KiroRepositoriesUpdate` | `repositories` with provider types and names. Malformed lists stay raw. A report does not prove a clone succeeded or permit accessing a repository. |
| `KiroSuggestedPrompts` | `prompts` as a list of suggested strings. No automatic prompting. |
| `KiroTurnTiming` | First-token timing (`ttft`) with required prompt-received and first-chunk timestamps, optional request/token timestamps and raw profiling data. Missing IDs are not filled from the current turn; conflicting IDs or out-of-order times stay raw. Corrections can follow earlier reports; do not count these as turns. |

Use `SessionUpdateReceived.GetKiroSessionInfo()` in `OnEvent` for the original `Fields`, including malformed, unknown and historical reports. Check `TryGetProperty` and `ValueKind` to distinguish absence from a wrong type. Invalid required queue, hook or inclusion shapes stay raw; malformed optional values project as null. The monitor skips matching `DuringLoad` updates and explicit `replay: true`, not `copy` or `replayId` alone. The raw and activity views describe the same report; do not count them twice. Treat all text as untrusted and potentially sensitive.
