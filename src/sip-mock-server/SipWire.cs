using System.Globalization;
using System.Text;

namespace Clc.Sip.MockServer;

internal sealed class SipFrameReader(Encoding encoding)
{
    internal const int MaximumFrameBytes = 16 * 1024;

    private readonly byte[] pending = new byte[4096];
    private readonly byte[] frame = new byte[MaximumFrameBytes];
    private readonly byte[] carriageReturn = encoding.GetBytes("\r");
    private readonly byte[] lineFeed = encoding.GetBytes("\n");
    private int offset;
    private int end;
    private bool skipLineFeed;

    internal async ValueTask<ReadOnlyMemory<byte>?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var length = 0;
        var width = carriageReturn.Length;
        while (true)
        {
            if (offset == end)
            {
                end = await stream.ReadAsync(pending, cancellationToken);
                offset = 0;
                if (end == 0)
                {
                    return length == 0 ? null : throw new InvalidDataException("Connection ended in an incomplete frame.");
                }
            }

            // Check CR/LF only on encoded code-unit boundaries, including UTF-16 split across reads.
            var count = Math.Min(end - offset, width - length % width);
            pending.AsSpan(offset, count).CopyTo(frame.AsSpan(length));
            offset += count;
            length += count;
            if (length % width != 0)
            {
                continue;
            }
            var last = frame.AsSpan(length - width, width);
            if (skipLineFeed)
            {
                skipLineFeed = false;
                if (last.SequenceEqual(lineFeed))
                {
                    length = 0;
                    continue;
                }
            }
            if (last.SequenceEqual(carriageReturn))
            {
                skipLineFeed = true;
                return frame.AsMemory(0, length - width);
            }
            if (length == MaximumFrameBytes)
            {
                throw new InvalidDataException("Frame exceeded the 16 KiB limit.");
            }
        }
    }
}

internal sealed record SipRequest(string Payload, string Code, string Header, char? Sequence,
    DateTimeOffset TransactionDate, DateTimeOffset? OptionalDate, IReadOnlyList<(string Id, string Value)> Fields)
{
    internal string this[string id] => Fields.FirstOrDefault(field => field.Id == id).Value ?? "";
    internal bool Has(string id) => Fields.Any(field => field.Id == id);
}

internal static class SipWire
{
    internal static SipRequest? Parse(ReadOnlySpan<byte> frame, ServerOptions options, TimeZoneInfo localZone, out bool checksummed)
    {
        checksummed = false;
        string text;
        try
        {
            text = options.TextEncoding.GetString(frame);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        if (text.Length < 2 || !Digits(text.AsSpan(0, 2)) || text.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            return null;
        }

        var code = text[..2];
        var headerLength = code switch
        {
            "09" => 39, "11" or "29" => 40, "17" or "35" or "65" => 20, "23" => 23,
            "37" => 27, "43" => 46, "63" => 33, "93" => 4, "97" => 2, "99" => 10, _ => -1
        };
        char? sequence = null;
        if (text.Length >= 8 && text.AsSpan(text.Length - 6, 2).SequenceEqual("AZ") && text[^1] != options.Delimiter)
        {
            checksummed = true;
            var checksumBytes = 4 * options.TextEncoding.GetByteCount("0");
            if (!text.AsSpan(text.Length - 4).Equals(SipChecksum.Calculate(frame[..^checksumBytes]), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            text = text[..^6];
            if (code != "97")
            {
                if (text.Length < 5 || !text.AsSpan(text.Length - 3, 2).SequenceEqual("AY") || !char.IsAsciiDigit(text[^1]))
                {
                    return null;
                }
                sequence = text[^1];
                text = text[..^3];
            }
        }

        if (headerLength == -1)
        {
            // Unknown commands can have their own positional layouts. Only their envelope is understood.
            return new(text, code, "", sequence, default, null, []);
        }
        if (text.Length < headerLength || code == "97" && text.Length != headerLength)
        {
            return null;
        }

        var header = text.AsSpan(2, headerLength - 2);
        if (!ReadHeader(code, header, localZone, out var transactionDate, out var optionalDate))
        {
            return null;
        }

        var fields = new List<(string Id, string Value)>();
        var singletons = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = headerLength; offset < text.Length;)
        {
            var end = text.IndexOf(options.Delimiter, offset);
            if (end < offset + 2 || end - offset - 2 > 255 || !char.IsAsciiLetterUpper(text[offset]) || !IdentifierCharacter(text[offset + 1]))
            {
                return null;
            }

            var id = text.Substring(offset, 2);
            if (id is "AY" or "AZ" || IsRequestSingleton(id) && !singletons.Add(id))
            {
                return null;
            }
            fields.Add((id, text[(offset + 2)..end]));
            offset = end + 1;
        }
        return new(text, code, header.ToString(), sequence, transactionDate, optionalDate, fields);
    }

    internal static byte[] Encode(string body, Encoding encoding, bool checksummed, char? sequence = null, bool corruptChecksum = false)
    {
        if (checksummed)
        {
            if (sequence is char digit)
            {
                body += $"AY{digit}";
            }
            body += "AZ";
            var checksum = SipChecksum.Calculate(encoding.GetBytes(body));
            body += corruptChecksum ? checksum == "0000" ? "0001" : "0000" : checksum;
        }
        return encoding.GetBytes(body + "\r");
    }

    private static bool ReadHeader(string code, ReadOnlySpan<char> header, TimeZoneInfo zone, out DateTimeOffset date, out DateTimeOffset? optionalDate)
    {
        date = default;
        optionalDate = null;
        switch (code)
        {
            case "93":
                return header[0] is >= '!' and <= '~' && header[1] is >= '!' and <= '~';
            case "97":
                return true;
            case "99":
                return header[0] is '0' or '1' or '2' && Digits(header[1..5]) && header[5] == '.' && Digits(header[6..]);
        }

        var dateOffset = code switch { "09" => 1, "11" or "29" or "43" => 2, "23" or "63" => 3, _ => 0 };
        if (!ReadDate(header.Slice(dateOffset, 18), zone, out date))
        {
            return false;
        }
        if (code is "09" or "11" or "29" or "43")
        {
            var otherDate = header.Slice(dateOffset + 18, 18);
            if (code is "09" or "43" || !otherDate.SequenceEqual("                  "))
            {
                if (!ReadDate(otherDate, zone, out var parsedDate))
                {
                    return false;
                }
                optionalDate = parsedDate;
            }
        }

        return code switch
        {
            "09" => header[0] is 'Y' or 'N',
            "11" or "29" => header[0] is 'Y' or 'N' && header[1] is 'Y' or 'N',
            "23" => Digits(header[..3]),
            "37" => Digits(header[18..22]) && header[22..].IndexOfAnyExceptInRange('A', 'Z') < 0,
            "43" => Digits(header[..2]) && Digits(header[38..]),
            "63" => Digits(header[..3]) && header[21..27].IndexOfAnyExcept(' ', 'Y') < 0 && header[27..].SequenceEqual("    "),
            _ => true
        };
    }

    private static bool ReadDate(ReadOnlySpan<char> value, TimeZoneInfo localZone, out DateTimeOffset date)
    {
        date = default;
        if (!value[8..11].SequenceEqual("   ") || !DateTime.TryParseExact(string.Concat(value[..8], value[12..]),
            "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var wallTime))
        {
            return false;
        }
        TimeSpan offset;
        if (value[11] == ' ')
        {
            if (localZone.IsInvalidTime(wallTime))
            {
                return false;
            }
            offset = LocalOffset(wallTime, localZone);
        }
        else
        {
            // SIP2 dates can use a single ANSI zone letter in the last timezone position.
            var hours = value[11] switch
            {
                'Z' => 0, >= 'A' and <= 'I' => value[11] - 'A' + 1, >= 'K' and <= 'M' => value[11] - 'A',
                >= 'N' and <= 'Y' => 'M' - value[11], _ => int.MaxValue
            };
            if (hours == int.MaxValue)
            {
                return false;
            }
            offset = TimeSpan.FromHours(hours);
        }
        var utcTicks = wallTime.Ticks - offset.Ticks;
        if (utcTicks < 0 || utcTicks > DateTime.MaxValue.Ticks)
        {
            return false;
        }
        date = new(wallTime, offset);
        return true;
    }

    // Apply the pre-transition offset to move generated times forward through a gap.
    internal static DateTimeOffset CalendarInstant(DateTime wallTime, TimeZoneInfo zone) =>
        new(wallTime, zone.IsInvalidTime(wallTime) ? zone.GetUtcOffset(wallTime.AddDays(-1)) : LocalOffset(wallTime, zone));

    private static TimeSpan LocalOffset(DateTime wallTime, TimeZoneInfo zone) =>
        zone.IsAmbiguousTime(wallTime) ? zone.GetAmbiguousTimeOffsets(wallTime).Min() : zone.GetUtcOffset(wallTime);

    private static bool Digits(ReadOnlySpan<char> value) => value.IndexOfAnyExceptInRange('0', '9') < 0;
    private static bool IdentifierCharacter(char c) => char.IsAsciiDigit(c) || c is >= 'A' and <= 'Z';
    private static bool IsRequestSingleton(string id) => id is "AA" or "AB" or "AC" or "AD" or "AJ" or "AO" or "AP"
        or "BI" or "BK" or "BO" or "BP" or "BQ" or "BV" or "CG" or "CH" or "CN" or "CO" or "CP" or "DE" or "VP";
}
