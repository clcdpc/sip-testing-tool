using System.Text;
using Clc.Sip.Helpers;

namespace Clc.Sip.Desktop.Services;

internal static class TranscriptExport
{
    public static async Task WriteAsync(Stream destination, string transcript, bool includeCredentials = false)
    {
        if (!includeCredentials)
        {
            transcript = string.Join('\n', transcript.Split('\n').Select(RedactLine));
        }
        await using var writer = new StreamWriter(destination, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteAsync(transcript.Replace("\n", Environment.NewLine));
    }

    private static string RedactLine(string line)
    {
        if (line.Length == 0) { return line; }
        if (line.StartsWith("--> ", StringComparison.Ordinal) || line.StartsWith("<-- ", StringComparison.Ordinal))
        {
            return line[..4] + SipLogFields.RedactCredentials(line[4..]);
        }
        return "[transcript line omitted: unrecognized format]";
    }
}
