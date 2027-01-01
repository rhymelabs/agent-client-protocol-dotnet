# RhymeLabs.Acp.Kiro

Use Kiro CLI V3 from a .NET 11 host. This independent prerelease adds model selection, session monitoring, usage reports and workflow controls to `RhymeLabs.Acp`. The client and contracts are transitive dependencies. The CLI is not bundled.

## Inspect available models

Launch an authenticated Kiro CLI with `kiro-cli acp --agent-engine=v3 --workspace-trust=untrusted`. [Connect the client and create a session](https://github.com/rhymelabs/agent-client-protocol-dotnet#drive-an-agent), then inspect the models Kiro offers for that session:

```csharp
using Acp;
using Acp.Kiro;

static async Task ListModelsAsync(AcpSession session, CancellationToken ct)
{
    var catalog = await session.GetKiroModelsAsync(ct);
    foreach (var model in catalog.Models)
        Console.WriteLine($"{model.Id}: {string.Join(", ", model.EffortLevels)}");
}
```

This example does not change the model or send a prompt. Prompts and workflow invocations can incur charges. Keep authorization in your host; a reported tool invocation is not a permission grant.

[Kiro setup and usage](https://github.com/rhymelabs/agent-client-protocol-dotnet#kiro-cli-v3) · [Report an issue](https://github.com/rhymelabs/agent-client-protocol-dotnet/issues)
