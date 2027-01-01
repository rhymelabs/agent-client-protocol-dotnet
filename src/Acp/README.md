# RhymeLabs.Acp

Connect a .NET 11 application to an [Agent Client Protocol v1](https://agentclientprotocol.com/protocol/v1/overview) agent. This independent prerelease client includes `RhymeLabs.Acp.Protocol` as a dependency. Import `Acp` and `Acp.Protocol` in C#.

## Stream a reply

Start the agent in your host, drain its stderr separately and pass its stdout and stdin as the two streams. Use a workspace you intend to share with the agent. Sending a prompt can incur model charges.

```csharp
using Acp;
using Acp.Protocol;

static async Task AskAsync(Stream stdout, Stream stdin, string workspace, CancellationToken ct)
{
    await using var client = await AcpClient.ConnectAsync(stdout, stdin, cancellationToken: ct);
    var session = await client.CreateSessionAsync(Path.GetFullPath(workspace), ct);
    await foreach (var item in session.PromptAsync("What does this project do?", ct))
    {
        if (item is SessionNotification { Update: AgentMessageChunk { Content: TextContent text } })
            Console.Write(text.Text);
        else if (item is PromptResponse reply)
            Console.WriteLine($"\nStop reason: {reply.StopReason}");
    }
}
```

Without a permission handler the client cancels permission requests. Your host still owns the process, streams and sandbox. Disposing the client does not stop the agent process.

[Session lifecycle and permissions](https://github.com/rhymelabs/agent-client-protocol-dotnet#drive-an-agent) · [Kiro CLI extensions](https://github.com/rhymelabs/agent-client-protocol-dotnet#kiro-cli-v3) · [Report an issue](https://github.com/rhymelabs/agent-client-protocol-dotnet/issues)
