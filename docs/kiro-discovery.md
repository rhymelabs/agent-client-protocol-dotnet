# Read-only Kiro discovery

Use `Acp.Kiro` with an existing ACP connection. The only helper below that sends an RPC is `ListKiroEventSourcesAsync`. None of these reports grants permission, confirms isolation, or authorizes tool execution.

## Notifications

Inspect `ExtensionNotification` in `AcpClientOptions.OnEvent`, independently of any `KiroSessionMonitor`. For example, to queue event inventories for later processing:

```csharp
var inventories = new System.Collections.Concurrent.ConcurrentQueue<KiroEventInventory>();
var options = new AcpClientOptions
{
    OnEvent = item =>
    {
        if (item is ExtensionNotification note && note.GetKiroEventStatus() is { } report)
            inventories.Enqueue(report);
    }
};
```

The callback runs on the connection reader. Do not block it or call back into the client. A push can arrive before the session opens. Use the **reported** `SessionId`, not the most recent request or prompt. Extension notifications do not establish live versus replay timing. The helpers do not merge snapshots, deduplicate rows, or change monitor state.

| Extension on `ExtensionNotification` | Report |
| --- | --- |
| `GetKiroMcpStatus()` | `_kiro/mcp/status`: server `Name` and wire `Status`, including unknown states. `Error`, `Tools`, `Prompts`, `Resources` and `ResourceTemplates` are JSON; `Undefined` means omitted, not empty. |
| `GetKiroEventStatus()` | `_kiro/events/status`: opaque `Source` IDs, optional labels, event types and reported subscriptions. A push need not include `subscriptions`. |
| `GetKiroResources()` | `_kiro/progressive_context/items_changed`, `_kiro/powers/items_changed` and `_kiro/steering/documents_changed`: distinct catalogs of items, powers and documents. No resource is fetched. |

Unrelated methods and missing or blank session IDs return `null`. Invalid server or event rows leave the notification raw rather than yielding a misleading partial list. Resource reports preserve unknown or missing `Status`; `Items` is `null` unless the status is `success` and the relevant array contains only objects. An empty list is evidence only about that one catalog report. Optional item fields such as `Scope` and `Uri` can be absent. Do not infer activation from a resource listing.

Use `Fields` or the original `ExtensionNotification.Params` for unknown fields. Treat these payloads, errors, names, descriptions and URIs as untrusted, potentially sensitive data; avoid logging whole reports.

## Event inventory request

```csharp
var inventory = await client.ListKiroEventSourcesAsync(session.Id, cancellationToken);
```

This requests `_kiro/events/list` with only `sessionId` for a resident session. It never opens or loads one. It requires the exact advertised extension method (`NotSupportedException` otherwise); seeing a status push is not sufficient. An omitted result session ID uses the request scope. A conflicting ID or malformed inventory throws `InvalidDataException`. JSON-RPC failures propagate as `AcpException` with `Code` and `ErrorData`; there is no retry or fallback to stale pushes.

For both push and list, `Subscriptions == null` means unreported, while `Subscriptions is []` means explicitly empty. Nonempty entries remain raw JSON because the observed list responses had no active subscriptions. Source discovery is not evidence of subscription, event delivery or support for managing subscriptions.

## Configuration

```csharp
var snapshot = session.GetKiroConfiguration();
var mode = snapshot.Mode?.CurrentValue;
var choices = snapshot.Mode?.Choices;
```

`Mode`, `Thinking`, `MemoryReflection`, `Autopilot`, `ContentCollection`, `OutputStyle` and `WorkflowLaunch` come from one `session.ConfigOptions` snapshot. Each exposes the original string value and typed ACP choices (groups flattened in order). No boolean conversion, defaults or policy interpretation are applied. A future value is retained when offered. Missing, duplicate, wrong-kind or malformed selectors and selections outside the offered choices yield `null` for that selector only. Raw options remain on the session.

Every catalog replaces the previous one. Read again after updates; use `WaitForConfigOptionAsync` with a deadline if waiting for an optional selector. During reload, replayed catalogs follow the ACP client's staging rules: a failed reload does not replace the open session's configuration.
