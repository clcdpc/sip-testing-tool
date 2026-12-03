using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Clc.Sip;

namespace sip_console
{
    public class SipConsoleCommandSequence
    {
        public string Host { get; set; }
        public int Port { get; set; }
        public string EncodingName { get; set; } = "UTF-8";
        public bool CheckChecksum { get; set; } = true;
        public int TransactionTimeoutSeconds { get; set; } = 15;

        public SipConsoleCommandSequence()
        {
        }

        public SipConsoleCommandSequence(string host, int port)
        {
            Host = host;
            Port = port;
        }

        public List<SipConsoleCommand> Commands { get; private set; } = new List<SipConsoleCommand>();

        public List<SipConsoleCommand> AddCommand(SipConsoleCommand command)
        {
            if (!command.Sequence.HasValue)
            {
                command.Sequence = (Commands.OrderByDescending(c => c.Sequence).FirstOrDefault()?.Sequence ?? 0) + 1;
            }

            Commands.Add(command);
            return Commands;
        }

        public List<SipResponse> Run() => Run(() => DateTime.Now);

        internal List<SipResponse> Run(Func<DateTime> localNow)
        {
            if (Uri.CheckHostName(Host) == UriHostNameType.Unknown || Port < 1 || Port > 65535)
            {
                throw new ArgumentException("Host and a port between 1 and 65535 are required.");
            }

            if (TransactionTimeoutSeconds is < 1 or > 300)
            {
                throw new ArgumentOutOfRangeException(nameof(TransactionTimeoutSeconds), "Use a transaction timeout between 1 and 300 seconds.");
            }

            Encoding encoding;
            try
            {
                encoding = Encoding.GetEncoding(EncodingName);
            }
            catch (ArgumentException)
            {
                throw new ArgumentException("EncodingName must identify a supported SIP text encoding.");
            }

            if (Commands is not { Count: > 0 })
                throw new ArgumentException("Commands must contain at least one command.");

            var prepared = new List<(SipConsoleCommand Command, string Body, Regex Matcher)>();
            var channelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < Commands.Count; i++)
            {
                var command = Commands[i] ?? throw new ArgumentException($"Command {i + 1} must be an object.");
                try
                {
                    if (string.IsNullOrWhiteSpace(command.Name))
                        throw new ArgumentException("Name is required for the PRTG channel.");
                    if (!channelNames.Add(command.Name.Trim()))
                        throw new ArgumentException("Name must be unique within this sensor.");
                    XmlConvert.VerifyXmlChars(command.Name);
                    prepared.Add((command, command.PrepareBody(encoding), command.CreateSuccessMatcher()));
                }
                catch (XmlException)
                {
                    throw new ArgumentException($"Command {i + 1}: Name contains a character invalid in PRTG XML.");
                }
                catch (ArgumentException ex)
                {
                    throw new ArgumentException($"Command {i + 1}: {ex.Message}");
                }
            }

            using var sip = new sip2(Host, Port)
            {
                TextEncoding = encoding,
                ValidateResponseChecksum = CheckChecksum,
                TransactionTimeout = TimeSpan.FromSeconds(TransactionTimeoutSeconds)
            };
            sip.Connect();

            var output = new List<SipResponse>(prepared.Count);
            foreach (var (command, body, matcher) in prepared.OrderBy(p => p.Command.Sequence))
            {
                var cmdString = SipConsoleCommand.Expand(body, localNow());
                var txn = sip.Custom(cmdString);
                if (txn.ConnectionReset)
                {
                    throw new IOException(txn.TransportError);
                }

                output.Add(new SipResponse(command, txn.Response, txn.ResponseTime, matcher)
                {
                    ChecksumStatus = txn.ChecksumStatus
                });
            }

            return output;
        }
    }
}
