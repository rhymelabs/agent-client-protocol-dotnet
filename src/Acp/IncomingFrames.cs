using System.Text.Json;
using System.Text.Unicode;

namespace Acp;

// Keep read-ahead across frames, but never buffer more than one maximum frame and its CRLF.
internal sealed class IncomingFrames
{
    readonly Stream input;
    readonly int limit;
    byte[] buffer;
    int start, end;

    public IncomingFrames(Stream input, int maxIncomingFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead) throw new ArgumentException("A readable stream is required.", nameof(input));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIncomingFrameBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxIncomingFrameBytes, Array.MaxLength - 2);
        this.input = input;
        limit = maxIncomingFrameBytes;
        buffer = new byte[Math.Min(8192, limit + 2)];
    }

    public async ValueTask<JsonElement?> ReadAsync(CancellationToken cancellationToken)
    {
        int scanned = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var unread = buffer.AsSpan(start, end - start);
            int newline = unread[scanned..].IndexOf((byte)'\n');
            var payload = newline < 0 ? unread : unread[..(scanned + newline)];
            // A trailing CR may still be the first byte of a split CRLF.
            if (payload.EndsWith("\r"u8)) payload = payload[..^1];
            if (payload.Length > limit)
                throw new InvalidDataException($"Incoming ACP frame exceeds {limit} bytes.");
            if (newline >= 0)
            {
                start += scanned + newline + 1;
                if (payload.Contains((byte)'\r')) throw new InvalidDataException("Unexpected CR in ACP frame.");
                // JsonElement can defer decoding strings (including unknown extension values).
                if (!Utf8.IsValid(payload)) throw new InvalidDataException("Invalid UTF-8 in ACP frame.");
                return JsonElement.Parse(payload, new JsonDocumentOptions { AllowDuplicateProperties = false });
            }

            scanned = unread.Length;
            if (start != 0)
            {
                unread.CopyTo(buffer);
                start = 0;
                end = scanned;
            }
            if (end == buffer.Length)
                Array.Resize(ref buffer, (int)Math.Min(buffer.Length * 2L, limit + 2));
            int count = await input.ReadAsync(buffer.AsMemory(end), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                if (end != 0) throw new InvalidDataException("Unterminated ACP frame at end of stream.");
                return null;
            }
            end += count;
        }
    }
}
