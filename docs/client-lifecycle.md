# Stream limits and saved sessions

## Incoming frames

`AcpClient.ConnectAsync` expects dedicated, cancellation-aware streams. The caller owns them. Set the limit **before** connecting; it applies to initialization, RPC replies, agent requests and notifications alike.

```csharp
var options = new AcpClientOptions { MaxIncomingFrameBytes = 4 * 1024 * 1024 };
await using var client = await AcpClient.ConnectAsync(input, output, options, ct);
```

The default is **8 MiB** (8,388,608 bytes). The allowed range is `1` through `Array.MaxLength - 2`; invalid values fail before initialization. The limit counts the UTF-8 bytes of one JSON text, including whitespace but excluding its required LF or CRLF. A frame exactly at the limit is valid. Select a limit appropriate for the largest expected message, including any encoded attachments. This bounds the incoming frame buffer, not total memory, decoded objects, outgoing messages or traffic volume.

The reader checks the limit as bytes arrive, without waiting for an oversized line to finish. Oversize, invalid UTF-8, embedded CR or an unterminated final frame fail with `InvalidDataException`. EOF between frames is a disconnect (`EndOfStreamException`). A framing or JSON error ends the connection: pending replies fail, configuration waits are interrupted and `ConnectionEnded.Error` identifies the failure. No frames are skipped to attempt recovery. Explicit disposal cancels the reader without closing the streams.

## Choose a session operation

Check the agent's initialization reply. An optional `sessionCapabilities` entry must be a JSON object, including `{}`. A method name, `_meta`, a listing or a relationship does not grant support or permission. The host must independently authorize the operation and select the exact session ID.

| Operation | Gate | Meaning |
| --- | --- | --- |
| `client.ListSessionsAsync(...)` | `sessionCapabilities.list` | Read one page. Does not open sessions. |
| `client.LoadSessionAsync(id, cwd, onReplay, ct)` | `loadSession: true` | Open with possible history replay. A failed load can deliver partial history. |
| `client.ResumeSessionAsync(id, cwd, ct)` | `sessionCapabilities.resume` | Open without requesting history. Sends just the saved ID and absolute working directory. |
| `session.ForkAsync(cwd, ct)` | `sessionCapabilities.fork` | Create a separate saved session from this open one. Returns a new ID, not a handle. |
| `session.CloseAsync(ct)` | `sessionCapabilities.close` | Release the active session; may interrupt agent work. Does not delete a saved session. |
| `client.DeleteSessionAsync(id, ct)` | `sessionCapabilities.delete` | Explicit, potentially destructive request to remove the saved entry from the agent's session list. Does not close a session. |

Resume is independent of load. It does not call a replay callback, create a replacement session or issue a prompt. Updates for this ID during resume reach the normal observers as `DuringResume`, not `DuringLoad`. This timing does not establish their origin. Early configuration for that ID is staged until success. The ID comes from the request, not an extension field in the result. On success, `SessionOpened` and `AcpSession.Initial` carry the `ResumeSessionResponse`. As with load, handles for the same open ID share one registration. A successful close invalidates them all; opening that ID later creates a fresh registration.

`session/fork` is **unstable**. Its handwritten request and response subset is based on the ACP Rust schema crate 1.5.0 (`unstable_session_fork`, wire v1) and Kiro's V3 handler. It is not in the pinned stable schema. The SDK sends the source `sessionId` and absolute `cwd` only. Use the intended workspace; the fork may carry history and settings. `SessionForked` reports the source and reply. A blank, already open or busy returned ID fails the connection. The client cannot verify global uniqueness. Neither the fork reply's configuration nor its modes change a live session. To work with the new ID on Kiro, explicitly load it where supported; never assume what was copied, that a tool was authorized, or that a relationship was established.

**Kiro V3:** fork after there is conversation history. The [alpha.9 check](kiro-v3.md#alpha9-validation) received `-32603` for a fresh, empty session. A separate session with a completed prompt forked and replayed successfully. That error code is not specific to empty history. The SDK never sends a prompt to create a fork point.

One ordinary session operation can be in flight per ID. A [prompt extension](kiro-interactions.md#send-a-user-instruction-during-a-prompt) can run alongside its own prompt. Deletion also requires that the ID **not be open on this connection**. Explicitly close first if appropriate; the SDK never closes automatically. A local conflict throws `InvalidOperationException` without writing. Other IDs remain independent. If the agent assigns a new session an ID already reserved by a pending operation, the connection fails instead of exposing conflicting handles.

Only a successful `session/delete` result produces `SessionDeleted` and returns `DeleteSessionResponse`. This is an acknowledgment, not proof of physical erasure or of inactivity on other connections. A JSON-RPC error raises `AcpException` with any agent error data. Cancellation before dispatch sends nothing. After dispatch, cancellation or transport loss can end all pending operations and leave the remote outcome **unknown**. There is no retry, fallback or rollback. Reconcile separately before considering another request.

**Compatibility:** `SessionStart` adds `ResumeSessionResponse`; `AcpEvent` and `KiroActivity` add `SessionDeleted` and `SessionForked`; `UpdateScope` adds `DuringResume`. Update exhaustive switches accordingly. Existing load and close observations keep their meanings. Unprojected reply fields remain available via `Extra` and `Meta`.
