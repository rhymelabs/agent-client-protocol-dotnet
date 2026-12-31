# Kiro workflows over ACP

`Acp.Kiro` separates connection observations, snapshots and explicit controls. None is an authorization decision. A `workflowLaunch` selection, `workflowsEnabled`, a recipe, a session ID and an advertised method are **not** permission to run a workflow. Check intended scope, current ownership, user intent and budget separately. The SDK does not change trust, approve steps or enable workflows.

## Observe without dispatching

Project `ExtensionNotification` in `AcpClientOptions.OnEvent`. If also using `KiroSessionMonitor`, pass the original event to it as usual. The existing `KiroWorkflowEvent` is another view of the same traffic, not another execution.

```csharp
using Acp;
using Acp.Kiro;

var reports = new System.Collections.Concurrent.ConcurrentQueue<KiroWorkflowNotification>();
var options = new AcpClientOptions
{
    OnEvent = item =>
    {
        if (item is ExtensionNotification note && note.GetKiroWorkflowNotification() is { } report)
            reports.Enqueue(report);
    }
};
```

Drain the queue outside the callback. Don't block, throw or call the client on the reader. Treat raw fields as potentially sensitive inputs, paths and outputs; avoid logging whole records.

- `KiroWorkflowLifecycle` identifies `ParentSessionId` and `WorkflowId`. A `KiroWorkflowNodeEvent` adds `NodeId` and optional `NodePath`. `CurrentNodeId` is progress, not a substitute for the event's node. Loops, branches and repeated starts can reuse node IDs.
- `KiroWorkflowNodeStarted.WorkerSessionId` comes only from a `step` node's `sessionId`. A later start may supply it. Don't substitute the parent, an attention entry or a peer. `KiroWorkflowLoopIteration` reports a separate `LoopId`; `KiroWorkflowWatchPoll` reports a poll outcome, not a run result.
- `KiroWorkflowRunStarted`, `KiroWorkflowNodePaused`, `KiroWorkflowPaused`, `KiroWorkflowNodeCompleted` and `KiroWorkflowRunCompleted` distinguish node and run boundaries. `node_complete` can report `failed`; `run_complete` can report `paused` or `aborted`. Check `Status`. Missing credit reports are not zero, and node and run totals can overlap.
- `KiroWorkflowRecipesChanged` uses **only** catalog `SessionId`, not a workflow or parent ID. Inspect `Recipes` and optional `WorkspacePaths` without fetching again. A recipe with `ValidationError` can still be listed.

The projection is stateless. Repeated frames stay repeated. Extension notifications do not carry ACP session-update load scope; delivery during load cannot establish freshness. `Fields` preserves the original parameters. Unknown methods or missing required fields yield `null` and remain available on the original notification. `steps_queued` has static emitter evidence only: `KiroWorkflowStepsQueued` projects the common envelope, not queue contents. No separate `node_failed` emitter was established.

## Read snapshots

With an existing `AcpClient`, use `ListKiroWorkflowsAsync(sessionId, ct)` and `ListKiroWorkflowRecipesAsync(sessionId, ct)` for `list` and `listRecipes`. These send `{sessionId}` only. Use `InspectKiroWorkflowAsync(workflowId, ct)` for `inspect` with `{workflowId}`. Inspection checks both returned workflow IDs and separates `State.ParentSessionId` from worker sessions in the `Root` tree. A run may say `running` while its steps are still pending. Inspection does not call `load` or replace an event subscription.

Snapshots expose the full `Result` and per-row `Fields`, including unmodeled plans and recipe metadata. Empty arrays are valid. Malformed required data raises `InvalidDataException` rather than returning a partial list. Session-scoped reads and inspection were observed on 3.12 and 3.14, including with workflows disabled.

## Create or load explicitly

`await client.CreateKiroWorkflowAsync(new KiroWorkflowCreateRequest(parentSessionId, workflowPath), ct)` sends `_kiro/workflow/new` with `{parentSessionId, workflowPath, inputs:{}}`. The path is passed to the agent, not opened locally. Supply `Inputs` as a string map and optional `WorkspacePaths` and `RunLabel` only for the intended scope. This is not a launch setting, a prompt or an invocation. Inline definitions are not wire-verified here and are not supported by this helper.

- Check `InitialState.ParentSessionId`, `InitialState.WorkflowId`, `Root` and optional `Warnings` before deciding whether to invoke separately. The SDK requires both workflow IDs to agree and the initial parent to match the request. `running` with a `pending` root is possible before invocation.
- `await client.LoadKiroWorkflowAsync(workflowId, ct)` sends `_kiro/workflow/load` with **only** `{workflowId}`. Both returned workflow IDs must match. Compare `State.ParentSessionId` with your expected parent before acting. `StepSessions` reports `NodeId`, `NodePath` and worker `SessionId`; it can be empty and does not open ACP sessions. Both operations retain the complete `Result`.
- Use `inspect` for a snapshot alone. Static handler evidence indicates `load` replaces the notification bridge for a resident run but can return disk state without installing one. A load reply proves neither ownership nor future delivery. Coordinate with other observers before loading.

Path creation and load were observed on 3.12 and 3.14 even with workflows disabled. Nonempty inputs, workspace paths, a run label, advisories and populated step sessions were observed on 3.12. Creation can be refused, including for a session held elsewhere (`SessionHeldElsewhereError`, static evidence); load can report `WorkflowNotFoundError`. Check `AcpException.ErrorData` rather than assuming a particular error from its code. Neither error triggers another operation.

## Explicit mutations — potentially billable

Each method below sends one request via `AcpClient.CallExtensionAsync` under `_kiro/workflow/`. The request/reply shapes were observed on 3.12. The [alpha.9 live check](kiro-v3.md#alpha9-validation) also exercised `invoke` on V3 with one synthetic step. It did not exercise pause, resume, cancel or retry. None runs in response to a notification, error, cancellation or disposal.

| Client method | Request | Immediate reply |
| --- | --- | --- |
| `InvokeKiroWorkflowAsync(workflowId, ct)` | `invoke` for an existing workflow | Echoed workflow ID and reported status, not completion |
| `PauseKiroWorkflowAsync(workflowId, reason, ct)` | `pause`, user-initiated | `Paused`, not proof that all workers stopped |
| `ResumeKiroWorkflowAsync(workflowId, reason, ct)` | `resume`, user-initiated | Echoed workflow ID and reported status |
| `CancelKiroWorkflowAsync(workflowId, reason, ct)` | `cancel`, user-initiated | `Ok` and **previous** status, not final state |
| `RetryKiroWorkflowNodeAsync(workflowId, nodeId, ct)` | `retry` targeting one node | Echoed workflow ID, status and reported retried IDs including that node |

Pause, resume and cancel send `initiator: "user"` and the supplied nonblank reason. Use only for an explicit user decision. Their reason is sent to the agent. Observed pause and cancel replies did not echo a workflow ID; correlation is by RPC ID. If a reply echoes the requested workflow or session ID, a conflicting value is rejected. Invocation, resumption and retry can start work or repeat side effects. Even an abort can wake a parent and consume credits. **Never delete as cleanup**: deletion of an uninvoked workflow has produced an unsolicited parent turn.

All reads and mutations check the exact advertised method (`NotSupportedException` if absent). Agent errors propagate as `AcpException` with `Code` and `ErrorData`. After dispatch, cancellation of the local wait, transport loss or an invalid reply (`InvalidDataException`) does not establish refusal or rollback. A cancellation token is not a workflow cancel request. Cancelling an in-flight extension call closes this ACP connection. Reconcile state, reconnecting if necessary; do not blindly retry. No implicit loading, prompting, retry, cancellation or deletion is performed.
