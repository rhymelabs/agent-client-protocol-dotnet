# RhymeLabs.Acp.Protocol

Read and write [Agent Client Protocol v1](https://agentclientprotocol.com/protocol/v1/overview) payloads without opening a connection. This independent .NET 11 prerelease provides C# contracts and source-generated `System.Text.Json` metadata for a subset of [schema-v1.39.1](https://github.com/agentclientprotocol/agent-client-protocol/releases/tag/schema-v1.39.1).

## Decode a prompt result

Pass the JSON-RPC response's `result` object, not the full envelope:

```csharp
using System.Text.Json;
using Acp.Protocol;

static string ReadStopReason()
{
    const string result = """{"stopReason":"end_turn"}""";
    var reply = JsonSerializer.Deserialize(result, AcpJson.Default.PromptResponse);
    return reply!.StopReason; // end_turn
}
```

The contracts do not validate every schema constraint or preserve the original JSON bytes. For sessions, streaming and permission callbacks, install `RhymeLabs.Acp` instead. It already includes these contracts.

[Contract guide](https://github.com/rhymelabs/agent-client-protocol-dotnet#contracts) · [Report an issue](https://github.com/rhymelabs/agent-client-protocol-dotnet/issues)
