using System.Text;

namespace Kitecue.Providers;

public sealed record SseMessage(string? Event, string Data);

/// <summary>
/// Incremental SSE stream parser that handles:
/// - multi-byte UTF-8 characters split across arbitrary byte chunks
/// - event/data lines split across read boundaries
/// - comment / keep-alive lines beginning with ':'
/// - '[DONE]' sentinel
/// </summary>
public static class SseParser
{
    public static async IAsyncEnumerable<SseMessage> ReadEventsAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        byte[] byteBuf = new byte[4096];
        char[] charBuf = new char[4096];
        var lineBuilder = new StringBuilder();
        var dataLines = new List<string>();
        string? currentEvent = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int bytesRead = await stream.ReadAsync(byteBuf.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                // Flush remaining decoder state & trailing line
                int flushed = decoder.GetChars(ReadOnlySpan<byte>.Empty, charBuf, flush: true);
                if (flushed > 0) lineBuilder.Append(charBuf, 0, flushed);

                if (lineBuilder.Length > 0)
                {
                    var rem = lineBuilder.ToString().TrimEnd('\r');
                    lineBuilder.Clear();
                    if (rem.StartsWith("event:", StringComparison.Ordinal))
                        currentEvent = rem[6..].TrimStart();
                    else if (rem.StartsWith("data:", StringComparison.Ordinal))
                        dataLines.Add(rem[5..].TrimStart());
                }

                if (dataLines.Count > 0)
                {
                    yield return new SseMessage(currentEvent, string.Join("\n", dataLines));
                }
                yield break;
            }

            int charsDecoded = decoder.GetChars(byteBuf.AsSpan(0, bytesRead), charBuf, flush: false);
            for (int i = 0; i < charsDecoded; i++)
            {
                char ch = charBuf[i];
                if (ch == '\n')
                {
                    string line = lineBuilder.ToString().TrimEnd('\r');
                    lineBuilder.Clear();

                    if (line.Length == 0)
                    {
                        if (dataLines.Count > 0)
                        {
                            string data = string.Join("\n", dataLines);
                            string? ev = currentEvent;
                            dataLines.Clear();
                            currentEvent = null;
                            if (data == "[DONE]")
                            {
                                yield return new SseMessage(ev, data);
                                yield break;
                            }
                            yield return new SseMessage(ev, data);
                        }
                        else
                        {
                            currentEvent = null;
                        }
                    }
                    else if (line[0] == ':')
                    {
                        // Comment / keep-alive heartbeat — ignore
                    }
                    else if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        currentEvent = line[6..].TrimStart();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        dataLines.Add(line[5..].TrimStart());
                    }
                }
                else
                {
                    lineBuilder.Append(ch);
                }
            }
        }
    }
}
