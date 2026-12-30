using System.Security.Cryptography;
using System.Text;
using Acp;
using Acp.Kiro;
using Acp.Protocol;

// Only constructed for the explicit two-prompt check. Do not put the label in the
// workspace, process arguments, environment, or the second session/prompt.
internal sealed class ContinuityCheck
{
    const string Acknowledgement = "NOTED";
    const string Question = "Using only our earlier exchange, what is the dispatch label for Project Wren? " +
        "Reply with just the exact label, or UNKNOWN if it was not provided. Do not use tools or files.";
    readonly string label = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    readonly StringBuilder replayedUser = new();
    readonly StringBuilder replayedAssistant = new();
    int permissionRequests;

    public AcpClientOptions Options => new()
    {
        RequestPermissionAsync = (_, _) =>
        {
            Interlocked.Increment(ref permissionRequests);
            return ValueTask.FromResult<string?>(null);
        }
    };

    public async Task IntroduceAsync(KiroSelection selection, CancellationToken ct)
    {
        string statement = $"In this fictional exercise, the dispatch label for Project Wren is {label}. " +
            $"For this conversation only. Do not use tools, write files, or save a memory. Reply with just {Acknowledgement}.";
        var reply = await ReadTurnAsync(selection.PromptAsync(statement, ct));
        Console.WriteLine($"First turn: exact acknowledgement={reply == Acknowledgement}");
        if (reply != Acknowledgement) throw new InvalidDataException("Unexpected acknowledgement.");
    }

    public void ObserveReplay(SessionNotification note)
    {
        switch (note.Update)
        {
            case UserMessageChunk { Content: TextContent text }: replayedUser.Append(text.Text); break;
            case AgentMessageChunk { Content: TextContent text }: replayedAssistant.Append(text.Text); break;
        }
    }

    public async Task RecallAsync(KiroSelection restored, CancellationToken ct)
    {
        bool fact = replayedUser.ToString().Contains(label, StringComparison.Ordinal);
        bool ack = replayedAssistant.ToString().Trim() == Acknowledgement;
        Console.WriteLine($"Load replay: user label={fact}; assistant acknowledgement={ack}");

        // Do not feed any replay text back into the prompt. Check the answer even if
        // the agent did not replay the transcript; these are independent observations.
        var answer = await ReadTurnAsync(restored.PromptAsync(Question, ct));
        Console.WriteLine($"Second turn: exact label={answer == label}");
        if (!fact || !ack || answer != label) throw new InvalidDataException("Continuity check failed.");
    }

    async Task<string> ReadTurnAsync(IAsyncEnumerable<PromptEvent> events)
    {
        var text = new StringBuilder();
        bool ended = false;
        await foreach (var item in events)
        {
            switch (item)
            {
                case SessionNotification { Update: AgentMessageChunk { Content: TextContent chunk } }:
                    text.Append(chunk.Text);
                    break;
                case SessionNotification { Update: ToolCall or ToolCallUpdateNotification }:
                    Console.Error.WriteLine("Unexpected tool activity; stopping.");
                    throw new InvalidDataException();
                case SessionNotification note when note.GetKiroModelEvent() != null:
                    Console.Error.WriteLine("Unexpected routing or fallback report; stopping.");
                    throw new InvalidDataException();
                case PromptResponse response:
                    ended = response.StopReason == "end_turn";
                    break;
            }
        }
        Console.WriteLine($"end_turn={ended}; permission requests={permissionRequests}");
        if (!ended || permissionRequests != 0) throw new InvalidDataException("Expected a text-only turn.");
        return text.ToString().Trim();
    }
}
