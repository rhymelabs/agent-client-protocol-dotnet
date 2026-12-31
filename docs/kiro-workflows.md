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

## Explicit mutations — potentially billable

Each method below sends one request via `AcpClient.CallExtensionAsync` under `_kiro/workflow/`. The request/reply shapes were observed on 3.12; advertisement on 3.14 alone does not establish current runtime behavior. None runs in response to a notification, error, cancellation or disposal.

| Client method | Request | Immediate reply |
| --- | --- | --- |
| `InvokeKiroWorkflowAsync(workflowId, ct)` | `invoke` for an existing workflow | Echoed workflow ID and reported status, not completion |
| `PauseKiroWorkflowAsync(workflowId, reason, ct)` | `pause`, user-initiated | `Paused`, not proof that all workers stopped |
| `ResumeKiroWorkflowAsync(workflowId, reason, ct)` | `resume`, user-initiated | Echoed workflow ID and reported status |
| `CancelKiroWorkflowAsync(workflowId, reason, ct)` | `cancel`, user-initiated | `Ok` and **previous** status, not final state |
| `RetryKiroWorkflowNodeAsync(workflowId, nodeId, ct)` | `retry` targeting one node | Echoed workflow ID, status and reported retried IDs including that node |

Pause, resume and cancel send `initiator: "user"` and the supplied nonblank reason. Use only for an explicit user decision. Their reason is sent to the agent. Observed pause and cancel replies did not echo a workflow ID; correlation is by RPC ID. If a reply echoes the requested workflow or session ID, a conflicting value is rejected. Invocation, resumption and retry can start work or repeat side effects. Even an abort can wake a parent and consume credits. **Never delete as cleanup**: deletion of an uninvoked workflow has produced an unsolicited parent turn.

All reads and mutations check the exact advertised method (`NotSupportedException` if absent). Agent errors propagate as `AcpException` with `Code` and `ErrorData`. After dispatch, cancellation of the local wait, transport loss or an invalid reply (`InvalidDataException`) does not establish refusal or rollback. A cancellation token is not a workflow cancel request. Cancelling an in-flight extension call closes this ACP connection. Reconcile state, reconnecting if necessary; do not blindly retry. No implicit loading, prompting, retry, cancellation or deletion is performed.
