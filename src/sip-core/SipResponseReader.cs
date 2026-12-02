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
                    // Preserve a co-read LF for existing regexes without waiting beyond CR.
                    skipLineFeed = true;
                    if (offset < end)
                    {
                        var lineFeed = encoding.GetBytes("\n");
                        if (buffer.AsSpan(offset, end - offset).StartsWith(lineFeed))
                        {
                            response.Append('\n');
                            offset += lineFeed.Length;
                            skipLineFeed = false;
                        }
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
}
