using System.IO.Pipelines;
using System.Text;
using System.Text.Json;

namespace Acp.Tests;

// A pair of real byte streams. The other end speaks hand-written JSON, not our contracts.
internal sealed class ScriptedAgent : IAsyncDisposable
{
    readonly Pipe toClient = new();
    readonly Pipe fromClient = new();
    readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
    readonly StreamReader reader;
    readonly StreamWriter writer;

    public ScriptedAgent()
    {
        reader = new(fromClient.Reader.AsStream());
        writer = new(toClient.Writer.AsStream(), new UTF8Encoding(false)) { AutoFlush = true };
    }

    public Stream Input => toClient.Reader.AsStream();
    public Stream Output => fromClient.Writer.AsStream();
    public CancellationToken Deadline => deadline.Token;

    public async Task<JsonElement> ReceiveAsync(string? method = null)
    {
        var line = await reader.ReadLineAsync(Deadline) ?? throw new EndOfStreamException();
        var frame = JsonElement.Parse(line);
        await Assert.That(frame.GetProperty("jsonrpc").GetString()).IsEqualTo("2.0");
        if (method is not null) await Assert.That(frame.GetProperty("method").GetString()).IsEqualTo(method);
        return frame;
    }

    public Task SendAsync(string json) => writer.WriteLineAsync(json.AsMemory(), Deadline);

    public Task AnnounceAsync(string sessionId, string options) =>
        SendAsync($$$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{{sessionId}}}}","update":{"sessionUpdate":"config_option_update","configOptions":{{{{options}}}}}}}""");

    public Task ReplyAsync(JsonElement request, string result) =>
        SendAsync($$"""{"jsonrpc":"2.0","id":{{request.GetProperty("id").GetRawText()}},"result":{{result}}} """);

    public async Task<AcpClient> ConnectAsync(AcpClientOptions? options = null, bool loadSession = false)
    {
        var client = AcpClient.ConnectAsync(Input, Output, options, Deadline);
        await ReplyAsync(await ReceiveAsync("initialize"), loadSession
            ? """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}"""
            : """{"protocolVersion":1}""");
        return await client;
    }

    public async Task<AcpSession> OpenAsync(AcpClient client, string id = "s")
    {
        var session = client.CreateSessionAsync(Environment.CurrentDirectory, Deadline);
        await ReplyAsync(await ReceiveAsync("session/new"), $$"""{"sessionId":"{{id}}"}""");
        return await session;
    }

    public void Disconnect() => writer.Close();

    public async ValueTask DisposeAsync()
    {
        await writer.DisposeAsync();
        reader.Dispose();
        await Input.DisposeAsync();
        await Output.DisposeAsync();
        deadline.Dispose();
    }
}
