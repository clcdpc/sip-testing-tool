using System.Xml.Linq;
using Newtonsoft.Json;

namespace sip_console;

public static class Program
{
    private const int MaximumSensorTextLength = 2000;

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine("Usage: sip-console <commands.json | inline-json>");
            return args.Length == 0 ? 2 : 0;
        }

        try
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var input = args[0].TrimStart();
            var inline = input.StartsWith('{') || (input.StartsWith('[') && !File.Exists(args[0]));
            var json = inline ? input : File.ReadAllText(args[0]);
            var sequence = ReadSequence(json);
            Console.WriteLine(FormatResults(sequence.Run()));
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(new XElement("prtg", new XElement("error", 1), new XElement("text", FormatSensorText(ex.Message))));
            return 1;
        }
    }

    private static SipConsoleCommandSequence ReadSequence(string json)
    {
        try
        {
            return JsonConvert.DeserializeObject<SipConsoleCommandSequence>(json)
                ?? throw new ArgumentException("The input must contain a SIP command sequence.");
        }
        catch (JsonException ex)
        {
            // Newtonsoft's conversion errors can quote the value, including credentials.
            var path = ex is JsonReaderException reader ? reader.Path : (ex as JsonSerializationException)?.Path;
            var location = JsonConvert.ToString(path ?? "", '"', StringEscapeHandling.EscapeNonAscii);
            throw new ArgumentException($"Invalid command sequence JSON at {location}.");
        }
    }

    public static string FormatResults(IEnumerable<SipResponse> results)
    {
        var output = new XElement("prtg");
        var failures = new List<string>();
        foreach (var result in results)
        {
            var failure = result.FailureReason;
            output.Add(new XElement("result",
                new XElement("channel", result.Command.Name),
                new XElement("value", failure == null ? 1 : 0),
                new XElement("valuelookup", "prtg.standardlookups.boolean.statetrueok")));
            if (failure != null)
            {
                failures.Add($"{result.Command.Name} failed. {failure}");
            }
        }

        if (failures.Count > 0)
        {
            output.Add(new XElement("text", FormatSensorText(string.Join(" ", failures))));
        }
        return output.ToString();
    }

    private static string FormatSensorText(string text)
    {
        // PRTG clips sensor messages at a number sign.
        text = text.Replace("#", "No. ");
        if (text.Length <= MaximumSensorTextLength)
        {
            return text;
        }

        const string ellipsis = "...";
        var length = MaximumSensorTextLength - ellipsis.Length;
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length] + ellipsis;
    }
}
