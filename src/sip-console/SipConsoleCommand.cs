using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Clc.Sip;
using Clc.Sip.Helpers;
using Newtonsoft.Json;

namespace sip_console
{
    public class SipConsoleCommand
    {
        private const string DefaultFieldTerminator = "|";
        private const string NowToken = "{now}";
        // NUL cannot occur in validated wire fields, so even a token spanning two fields stays literal.
        private const string TimestampSlot = "\0";
        // Cover every timestamp digit and space using the same format and width as a real send.
        private static readonly string ValidationTimestamp = new DateTime(1987, 6, 25, 13, 45, 9).ToSipString();

        public int? Sequence { get; set; }
        public string Name { get; set; }
        public string Method { get; set; }
        public string FixedFields { get; set; }
        public Dictionary<string, string> VariableFields { get; set; } = new Dictionary<string, string>();
        public string SuccessRegex { get; set; }
        public string FieldTerminator { get; set; } = DefaultFieldTerminator;

        private static readonly Dictionary<string, string> ParameterNameMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["patronBarcode"] = "AA",
            ["itemBarcode"] = "AB",
            ["patronPin"] = "AD",
            ["itemProperties"] = "CH",
            ["feeAcknowledged"] = "BO",
            ["vendorProfile"] = "VP",
            ["locationCode"] = "CP",
            ["sipUsername"] = "CN",
            ["sipPassword"] = "CO",
            ["itemTitle"] = "AJ",
        };

        public string ToCommandString() => Expand(PrepareBody(Encoding.UTF8), DateTime.Now);

        internal static string Expand(string body, DateTime now) => body.Replace(TimestampSlot, now.ToSipString());

        internal Regex CreateSuccessMatcher()
        {
            if (string.IsNullOrWhiteSpace(SuccessRegex))
                return null;

            try
            {
                return new Regex(SuccessRegex, RegexOptions.None, TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException)
            {
                throw new ArgumentException("SuccessRegex must be a valid .NET regular expression.");
            }
        }

        internal string PrepareBody(Encoding encoding)
        {
            var fieldTerminator = string.IsNullOrEmpty(FieldTerminator) && VariableFields is not { Count: > 0 }
                ? DefaultFieldTerminator : FieldTerminator;
            if (fieldTerminator?.Length != 1 || fieldTerminator[0] is '\r' or '\n' or '\0'
                || encoding.GetString(encoding.GetBytes(fieldTerminator)) != fieldTerminator)
            {
                throw new ArgumentException("FieldTerminator must be one character supported by the selected SIP encoding, excluding CR, LF, and NUL.");
            }

            var delimiter = fieldTerminator[0];
            if (Method?.Length != 2 || !Method.All(char.IsAsciiDigit))
            {
                throw new ArgumentException("Method must be a two-digit SIP command code.");
            }

            var message = new StringBuilder(Method);
            void AppendField(string field, string template, string fixedHeaderCommand = null)
            {
                var sample = template?.Replace(NowToken, ValidationTimestamp);
                sip2.ValidateFieldValue(field, sample, delimiter, encoding, fixedHeaderCommand);
                if (sample != null && encoding.GetString(encoding.GetBytes(sample)) != sample)
                    throw new ArgumentException($"SIP {field} cannot be represented in the selected encoding.");

                message.Append(template?.Replace(NowToken, TimestampSlot));
            }

            AppendField(nameof(FixedFields), FixedFields, Method);
            if (Method == "37" && VariableFields?.ContainsKey("BV") != true)
            {
                throw new ArgumentException("Fee Paid requires a payment amount in SIP field BV.");
            }

            foreach (var (key, input) in VariableFields ?? [])
            {
                var identifier = ParameterNameMap.GetValueOrDefault(key, key);
                if (!SipLogFields.IsFieldIdentifier(identifier))
                {
                    var label = JsonConvert.ToString(key, '"', StringEscapeHandling.EscapeNonAscii);
                    throw new ArgumentException($"Invalid variable field identifier {label}. Use a field alias or an uppercase ASCII letter followed by an uppercase letter or digit.");
                }

                sip2.ValidateFieldValue($"field identifier {identifier}", identifier, delimiter, encoding);
                var value = input;
                if (Method == "37" && identifier == "BV")
                {
                    sip2.ValidateFieldValue(identifier, value, delimiter, encoding);
                    if (!sip2.TryParseFeeAmount(value, ".", out var amount))
                    {
                        throw new ArgumentException("Enter a non-negative payment amount in SIP field BV using digits and an optional decimal point. The amount must fit exactly in decimal precision and range.");
                    }

                    value = amount.ToString(CultureInfo.InvariantCulture);
                }

                message.Append(identifier);
                AppendField(identifier, value);
                message.Append(delimiter);
            }

            return message.ToString();
        }
    }
}
