using System.Diagnostics;
using System.Text.Json;
using Acp;
using Acp.Kiro;

if (args is not ["--live", var modelId, var effort, .. var rest] || rest is not ([] or ["--reload"] or ["--continuity"]) ||
    string.IsNullOrWhiteSpace(modelId) || string.IsNullOrWhiteSpace(effort))
{
    Console.Error.WriteLine("Usage: dotnet run --project tools/KiroProbe -- --live <model-id> <effort> [--reload | --continuity]");
    Console.Error.WriteLine("Only --continuity sends prompts (two potentially billable turns).");
    return 2;
}

var continuity = rest is ["--continuity"] ? new ContinuityCheck() : null;
var root = Directory.CreateTempSubdirectory("acp-kiro-");
string stage = "launch";
try
{
    var workspace = root.CreateSubdirectory("workspace").FullName;
    var start = new ProcessStartInfo("kiro-cli")
    {
        ArgumentList = { "acp", "--agent-engine=v3", "--auth-method=cli", "--workspace-trust=untrusted" },
        WorkingDirectory = workspace,
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    start.Environment["KIRO_HOME"] = root.CreateSubdirectory("home").FullName;
    string sessionId = await CheckAsync(start, null);
    if (rest.Length > 0) await CheckAsync(start, sessionId);
    return 0;
}
catch (Exception error)
{
    // Do not print raw agent errors, stdio, session IDs, credentials or paths.
    var detail = error switch
    {
        AcpException rpc => $"ACP error {rpc.Code}",
        JsonException json => $"invalid JSON at {json.Path}",
        KiroSelectionException => "unsupported or unconfirmed selection",
        OperationCanceledException or TimeoutException => "timeout",
        _ => error.GetType().Name
    };
    Console.Error.WriteLine($"Kiro probe failed during {stage}: {detail}.");
    return 1;
}
finally
{
    root.Delete(recursive: true);
}

async Task<string> CheckAsync(ProcessStartInfo start, string? savedId)
{
    stage = "launch";
    using var process = Process.Start(start) ?? throw new IOException("Kiro CLI did not start.");
    var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(continuity == null ? 45 : 105));
    var ct = deadline.Token;
    try
    {
        stage = "initialize";
        await using var client = await AcpClient.ConnectAsync(process.StandardOutput.BaseStream,
            process.StandardInput.BaseStream, continuity?.Options, ct);
        var caps = client.Agent.GetKiroCapabilities();
        Console.WriteLine($"ACP v{client.Agent.ProtocolVersion}; loadSession={client.Agent.AgentCapabilities?.LoadSession == true}; " +
            $"sharedModelPicker={caps.SharedModelPicker}; modelFallbackReporting={caps.ModelFallbackReporting}; " +
            $"extensions={caps.ExtensionMethods.Count}");

        if (rest.Length > 0 && client.Agent.AgentCapabilities?.LoadSession != true)
            throw new NotSupportedException("Agent cannot reload sessions.");
        if (savedId != null)
        {
            stage = "session/load";
            var loaded = await client.LoadSessionAsync(savedId, start.WorkingDirectory,
                continuity == null ? null : continuity.ObserveReplay, ct);
            stage = "restored configuration";
            var restored = await loaded.ConfirmKiroModelAsync(modelId, effort, ct);
            Console.WriteLine($"After restart: {restored.Confirmed.CurrentModelId} / {restored.Confirmed.CurrentEffort}");
            if (continuity != null)
            {
                stage = "recall";
                await continuity.RecallAsync(restored, ct);
            }
            return loaded.Id;
        }

        stage = "session/new";
        var session = await client.CreateSessionAsync(start.WorkingDirectory, ct);
        stage = "model discovery";
        var initial = await session.GetKiroModelsAsync(ct);
        Console.WriteLine($"Models: {initial.Models.Count}; initial: {initial.CurrentModelId} / {initial.CurrentEffort ?? "unset"}");
        stage = "model and effort selection";
        var selected = await session.SelectKiroModelAsync(modelId, effort, ct);
        var model = selected.Confirmed.Models.Single(m => m.Id == modelId);
        Console.WriteLine($"Efforts: {string.Join(", ", model.EffortLevels)}; default: {model.DefaultEffort ?? "unset"}");
        Console.WriteLine($"Confirmed: {selected.Confirmed.CurrentModelId} / {selected.Confirmed.CurrentEffort}");
        if (continuity != null)
        {
            stage = "first turn";
            await continuity.IntroduceAsync(selected, ct);
        }
        return session.Id;
    }
    finally
    {
        process.StandardInput.Close();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
