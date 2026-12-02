using System.Text;

namespace Clc.Sip;

internal sealed class SipResponseReader
{
    internal const int MaximumResponseBytes = 1024 * 1024;

    private readonly byte[] buffer = new byte[4096];
    private int offset;
    private int end;
    private bool skipLineFeed;

    public async ValueTask<string> ReadAsync(Stream stream, Encoding encoding, CancellationToken cancellationToken)
    {
        var response = new StringBuilder();
        var decoder = encoding.GetDecoder();
        var decoded = new char[encoding.GetMaxCharCount(4)];
        var length = 0;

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
                        continue;
                    }
                }

                response.Append(character);
                if (character == '\r')
                {
                    skipLineFeed = true;
                    return response.ToString();
                }
            }

            if (length >= MaximumResponseBytes)
            {
                throw new IOException("The SIP response exceeded the 1 MiB limit.");
            }
        }
    }
}
