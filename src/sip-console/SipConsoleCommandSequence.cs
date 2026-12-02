using System.Text;
using Clc.Sip;
using Newtonsoft.Json;

namespace sip_console
{
    public class SipConsoleCommandSequence
    {
        public string Host { get; set; }
        public int Port { get; set; }
        public string EncodingName { get; set; } = "UTF-8";
        public bool CheckChecksum { get; set; } = true;
        public int TransactionTimeoutSeconds { get; set; } = 15;

        int _seq = -1;

        [JsonIgnore]
        public int Sequence => _seq == 9 ? 0 : ++_seq;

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

        public List<SipResponse> Run()
        {
            var output = new List<SipResponse>();

            if (string.IsNullOrWhiteSpace(Host) || Port < 1 || Port > 65535)
            {
                throw new ArgumentException("Host and a port between 1 and 65535 are required.");
            }

            if (TransactionTimeoutSeconds is < 1 or > 300)
            {
                throw new ArgumentOutOfRangeException(nameof(TransactionTimeoutSeconds), "Use a transaction timeout between 1 and 300 seconds.");
            }

            using var sip = new sip2(Host, Port)
            {
                TextEncoding = Encoding.GetEncoding(EncodingName),
                ValidateResponseChecksum = CheckChecksum,
                TransactionTimeout = TimeSpan.FromSeconds(TransactionTimeoutSeconds)
            };
            sip.Connect();

            foreach (var cmd in Commands.OrderBy(c => c.Sequence))
            {
                var cmdString = cmd.ToCommandString(sip.TextEncoding);
                var txn = sip.Custom(cmdString);
                if (txn.ConnectionReset)
                {
                    throw new IOException(txn.TransportError);
                }

                output.Add(new SipResponse(cmd, txn.Response, txn.ResponseTime)
                {
                    ChecksumStatus = txn.ChecksumStatus
                });
            }

            return output.OrderBy(o => o.Command.Sequence).ToList();
        }
    }
}
