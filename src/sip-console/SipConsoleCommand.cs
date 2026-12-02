using System.Globalization;
using System.Text;
using Clc.Sip;

namespace sip_console
{
    public class SipConsoleCommand
    {
        private const string DefaultFieldTerminator = "|";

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

        public string ToCommandString() => ToCommandString(Encoding.UTF8);

        internal string ToCommandString(Encoding encoding)
        {
            var fieldTerminator = string.IsNullOrEmpty(FieldTerminator) && VariableFields is not { Count: > 0 }
                ? DefaultFieldTerminator : FieldTerminator;
            if (fieldTerminator?.Length != 1 || fieldTerminator[0] is '\r' or '\n' or '\0'
                || encoding.GetString(encoding.GetBytes(fieldTerminator)) != fieldTerminator)
            {
                throw new ArgumentException("FieldTerminator must be one character supported by the selected SIP encoding, excluding CR, LF, and NUL.");
            }

            var delimiter = fieldTerminator[0];
            var now = DateTime.Now.ToSipString();
            var method = Method?.Replace("{now}", now);
            var fixedFields = FixedFields?.Replace("{now}", now);
            sip2.ValidateFieldValue(nameof(Method), method, delimiter, encoding);
            sip2.ValidateFieldValue(nameof(FixedFields), fixedFields, delimiter, encoding);
            if (method?.Length != 2 || !method.All(char.IsAsciiDigit))
            {
                throw new ArgumentException("Method must be a two-digit SIP command code.");
            }

            if (method == "37" && VariableFields?.ContainsKey("BV") != true)
            {
                throw new ArgumentException("Fee Paid requires a payment amount in SIP field BV.");
            }

            var message = new StringBuilder().Append(method).Append(fixedFields);
            foreach (var (key, input) in VariableFields ?? [])
            {
                var identifier = ParameterNameMap.GetValueOrDefault(key, key);
                var value = input?.Replace("{now}", now);
                sip2.ValidateFieldValue("variable field identifier", identifier, delimiter, encoding);
                sip2.ValidateFieldValue(identifier, value, delimiter, encoding);
                if (method == "37" && identifier == "BV")
                {
                    if (!sip2.TryParseFeeAmount(value, ".", out var amount))
                    {
                        throw new ArgumentException("Enter a non-negative payment amount in SIP field BV using digits and an optional decimal point. The amount must fit exactly in decimal precision and range.");
                    }

                    value = amount.ToString(CultureInfo.InvariantCulture);
                }

                message.Append(identifier).Append(value).Append(delimiter);
            }

            return message.ToString();
        }
    }
}
