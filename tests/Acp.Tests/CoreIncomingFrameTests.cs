using System.IO.Pipelines;
using System.Text;

namespace Acp.Tests;

public class CoreIncomingFrameTests
{
    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(int.MaxValue)]
    public async Task Invalid_limit_is_rejected_before_initialize(int limit)
    {
        using var output = new MemoryStream();
        await Assert.That(async () => await AcpClient.ConnectAsync(Stream.Null, output, new() { MaxIncomingFrameBytes = limit }))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(output.Length).IsEqualTo(0L);
    }

    [Test]
    [Arguments(128)]
    [Arguments(9000)]
    public async Task Exact_byte_limit_accepts_split_UTF8_and_CRLF_then_buffered_LF_frames(int limit)
    {
        await using var peer = new ScriptedAgent();
        // Each flush waits for consumption, so the two splits don't depend on scheduling.
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var input = pipe.Reader.AsStream();
        var events = new List<AcpEvent>();
        var connecting = AcpClient.ConnectAsync(input, peer.Output,
            new() { MaxIncomingFrameBytes = limit, OnEvent = events.Add }, peer.Deadline);
        var init = await peer.ReceiveAsync("initialize");
        string reply = $$$"""{"jsonrpc":"2.0","id":{{{init.GetProperty("id")}}},"result":{"protocolVersion":1,"extra":"🌍"}}""";
        var bytes = Encoding.UTF8.GetBytes(new string(' ', limit - Encoding.UTF8.GetByteCount(reply)) + reply + "\r");
        int split = Array.IndexOf(bytes, (byte)0xf0) + 1;
        await pipe.Writer.WriteAsync(bytes.AsMemory(0, split), peer.Deadline);
        await pipe.Writer.WriteAsync(bytes.AsMemory(split), peer.Deadline);
        await Assert.That(connecting.IsCompleted).IsFalse();
        await pipe.Writer.WriteAsync("\n"u8.ToArray(), peer.Deadline);
        await using var client = await connecting;
        const string notice = """{"jsonrpc":"2.0","method":"_notice"}""";
        var creating = client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline);
        var create = await peer.ReceiveAsync("session/new");
        string opened = $$$"""{"jsonrpc":"2.0","id":{{{create.GetProperty("id")}}},"result":{"sessionId":"s"}}""";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(notice + "\n" + opened.PadRight(limit) + "\n"), peer.Deadline);
        await creating;
        await Assert.That(events is [ExtensionNotification { Method: "_notice" }, SessionOpened]).IsTrue();
        await Assert.That(client.Agent.Extra!["extra"].GetString()).IsEqualTo("🌍");
    }

    [Test]
    public async Task One_byte_over_fails_all_pending_calls_and_waiters_without_dispatching_or_resyncing()
    {
        const int limit = 128;
        await using var peer = new ScriptedAgent();
        var events = new List<AcpEvent>();
        await using (var client = await peer.ConnectAsync(new() { MaxIncomingFrameBytes = limit, OnEvent = events.Add }))
        {
            var a = await peer.OpenAsync(client, "a");
            var b = await peer.OpenAsync(client, "b");
            var waiting = a.WaitForConfigOptionAsync("flag", peer.Deadline);
            var one = a.SetConfigOptionAsync("flag", true, peer.Deadline);
            var two = b.SetConfigOptionAsync("flag", false, peer.Deadline);
            await peer.ReceiveAsync("session/set_config_option");
            await peer.ReceiveAsync("session/set_config_option");
            const string notice = """{"jsonrpc":"2.0","method":"_é"}""";
            var oversized = notice.PadRight(limit);
            await Assert.That(Encoding.UTF8.GetByteCount(oversized)).IsEqualTo(limit + 1);
            await peer.SendAsync(oversized + "\n" + notice);
            await Assert.That(async () => await one).Throws<InvalidDataException>();
            await Assert.That(async () => await two).Throws<InvalidDataException>();
            await Assert.That(async () => await waiting).Throws<IOException>();
            await Assert.That(async () => await client.CreateSessionAsync(Environment.CurrentDirectory, peer.Deadline)).Throws<IOException>();
        }
        await Assert.That(events is [SessionOpened, SessionOpened, ConnectionEnded { Error: InvalidDataException }]).IsTrue();
    }

    [Test]
    [Arguments("oversized")]
    [Arguments("invalid-utf8")]
    [Arguments("bare-cr")]
    [Arguments("missing-newline")]
    public async Task Bad_framing_never_completes_initialize(string kind)
    {
        await using var peer = new ScriptedAgent();
        var pipe = new Pipe();
        await using var input = pipe.Reader.AsStream();
        var connecting = AcpClient.ConnectAsync(input, peer.Output, new() { MaxIncomingFrameBytes = 128 }, peer.Deadline);
        var init = await peer.ReceiveAsync("initialize");
        string reply = $$$"""{"jsonrpc":"2.0","id":{{{init.GetProperty("id")}}},"result":{"protocolVersion":1,"extra":"?"}}""";
        var bytes = Encoding.UTF8.GetBytes(kind switch
        {
            "oversized" => reply.PadRight(129), // No newline or EOF: fail as soon as the limit is crossed.
            "missing-newline" => reply,
            "bare-cr" => "\r" + reply + "\n",
            _ => reply + "\n"
        });
        if (kind == "invalid-utf8") bytes[Array.IndexOf(bytes, (byte)'?')] = 0xff;
        await pipe.Writer.WriteAsync(bytes, peer.Deadline);
        if (kind == "missing-newline") await pipe.Writer.CompleteAsync();
        await Assert.That(async () => await connecting).Throws<InvalidDataException>();
    }

    [Test]
    public async Task Cancellation_interrupts_a_partial_frame_and_leaves_streams_open()
    {
        await using var peer = new ScriptedAgent();
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var input = pipe.Reader.AsStream();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(peer.Deadline);
        var connecting = AcpClient.ConnectAsync(input, peer.Output, cancellationToken: cancel.Token);
        await peer.ReceiveAsync("initialize");
        await pipe.Writer.WriteAsync("{"u8.ToArray(), peer.Deadline);
        await cancel.CancelAsync();
        await Assert.That(async () => await connecting.WaitAsync(TimeSpan.FromSeconds(2))).Throws<OperationCanceledException>();
        await Assert.That(input.CanRead && peer.Output.CanWrite).IsTrue();
    }
}
