using System.Text;

namespace Clc.Sip.Helpers;

public static partial class SipLogFields
{
    private const string OmittedMessage = "[message omitted: unrecognized SIP structure]";

    public static string RedactCredentials(string message)
    {
        if (message.Length == 0) { return message; }
        if (message.Length < 2 || message.Any(char.IsControl)) { return OmittedMessage; }
        var headerLength = SipFixedFields.HeaderLength(message.AsSpan(0, 2));
        if (headerLength < 0 || headerLength > message.Length || message.AsSpan(2, headerLength - 2).Contains('|')
            || ContainsCredentialTag(message.AsSpan(2, Math.Min(message.Length, headerLength + 1) - 2)))
        {
            return OmittedMessage;
        }

        var output = new StringBuilder().Append(message.AsSpan(0, headerLength));
        var changed = false;
        for (var offset = headerLength; offset < message.Length;)
        {
            var end = VariableFieldEnd(message, offset);
            if (end - offset < 2) { return OmittedMessage; }
            var identifier = message.AsSpan(offset, 2);
            var value = message.AsSpan(offset + 2, end - offset - 2);
            var terminated = end < message.Length && message[end] == '|';
            var credential = IsCredentialTag(identifier, StringComparison.OrdinalIgnoreCase);
            if (credential)
            {
                output.Append(identifier);
                if (!value.IsEmpty)
                {
                    output.Append("[redacted]");
                    changed = true;
                }
            }
            else if (!IsFieldIdentifier(identifier))
            {
                return OmittedMessage;
            }
            else if (identifier.SequenceEqual("AZ"))
            {
                if (end != message.Length || value.Length != 4 || !value.ToString().All(Uri.IsHexDigit)) { return OmittedMessage; }
                output.Append("AZ").Append(changed ? "[omitted]" : value);
            }
            else if (identifier.SequenceEqual("AY"))
            {
                if (value.Length != 1 || !char.IsAsciiDigit(value[0])) { return OmittedMessage; }
                output.Append(identifier).Append(value);
            }
            else if (!terminated)
            {
                return OmittedMessage;
            }
            // A missing delimiter can make a credential look like part of another field's value.
            else if (ContainsCredentialTag(message.AsSpan(offset + 1, end - offset - 1)))
            {
                output.Append(identifier).Append("[omitted: ambiguous field]");
                changed = true;
            }
            else
            {
                output.Append(identifier).Append(value);
            }

            if (terminated) { output.Append('|'); }
            offset = terminated ? end + 1 : end;
        }
        return changed ? output.ToString() : message;
    }

    private static bool ContainsCredentialTag(ReadOnlySpan<char> value)
    {
        for (var index = 0; index + 1 < value.Length; index++)
        {
            if (IsCredentialTag(value.Slice(index, 2), StringComparison.Ordinal)) { return true; }
        }
        return false;
    }

    private static bool IsCredentialTag(ReadOnlySpan<char> identifier, StringComparison comparison) =>
        identifier.Equals("AC", comparison) || identifier.Equals("AD", comparison) || identifier.Equals("CO", comparison);
}
