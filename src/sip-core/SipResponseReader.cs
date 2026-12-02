using System.Net.Sockets;
using System.Text;

namespace Clc.Sip;

internal sealed class SipResponseReader
{
    internal const int MaximumResponseBytes = 1024 * 1024;

    private readonly byte[] buffer = new byte[4096];
    private int offset;
    private int end;
    private bool skipLineFeed;

    public async ValueTask<(string Text, int ChecksumPrefixSum)> ReadAsync(Stream stream, Encoding encoding, CancellationToken cancellationToken)
    {
        var response = new StringBuilder();
        var decoder = encoding.GetDecoder();
        var decoded = new char[encoding.GetMaxCharCount(4)];
        var length = 0;
        var byteSum = 0;
        var checksumPrefixSum = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset == end)
            {
                end = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                offset = 0;
                if (end == 0)
                {
                    throw new EndOfStreamException("The SIP server closed the connection before sending a complete response.");
                }
            }

            // Decode up to the exact frame boundary, leaving subsequent bytes in their original encoding.
            byteSum += buffer[offset];
            var count = decoder.GetChars(buffer, offset++, 1, decoded, 0);
            ++length;
            for (var i = 0; i < count; i++)
            {
                var character = decoded[i];
                if (skipLineFeed)
                {
                    skipLineFeed = false;
                    if (character == '\n')
                    {
                        length = 0;
                        byteSum = 0;
                        continue;
                    }
                }

                if (character == 'Z' && response.Length > 0 && response[^1] == 'A')
                {
                    checksumPrefixSum = byteSum;
                }

                response.Append(character);
                if (character == '\r')
                {
                    var hasLineFeed = await TryConsumeLineFeedAsync(stream, encoding, cancellationToken).ConfigureAwait(false);
                    skipLineFeed = !hasLineFeed;
                    if (hasLineFeed)
                    {
                        response.Append('\n');
                    }

                    return (response.ToString(), checksumPrefixSum);
                }
            }

            if (length >= MaximumResponseBytes)
            {
                throw new IOException("The SIP response exceeded the 1 MiB limit.");
            }
        }
    }

    private async ValueTask<bool> TryConsumeLineFeedAsync(Stream stream, Encoding encoding, CancellationToken cancellationToken)
    {
        var lineFeed = encoding.GetBytes("\n");
        while (true)
        {
            var unread = buffer.AsSpan(offset, end - offset);
            if (unread.StartsWith(lineFeed))
            {
                offset += lineFeed.Length;
                return true;
            }

            // CR has already completed the response. Read optional LF bytes only when queued.
            if (!lineFeed.AsSpan().StartsWith(unread) || stream is not NetworkStream { DataAvailable: true })
            {
                return false;
            }

            unread.CopyTo(buffer);
            offset = 0;
            end = unread.Length;
            var count = await stream.ReadAsync(buffer.AsMemory(end, lineFeed.Length - end), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return false;
            }

            end += count;
        }
    }
}
