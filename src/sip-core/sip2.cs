using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Clc.Sip
{
    public class sip2 : IDisposable
    {
        public Encoding TextEncoding { get; set; } = Encoding.UTF8;
        public bool ValidateResponseChecksum { get; set; } = true;

        public string hostname = "";
        public int port;

        public string language = "000";

        public string AP = "";
        public string AO = "";
        public string VP = "";
        public string CP = "";

        StringBuilder messageBuilder = new StringBuilder();

        public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
        public TimeSpan TransactionTimeout { get; init; } = TimeSpan.FromSeconds(15);

        private readonly object connectionLock = new();
        private volatile Connection connection;
        private bool disposed;

        private sealed class Connection
        {
            public TcpClient Socket { get; } = new();
            public SipResponseReader Reader { get; } = new();
        }

        private const char FieldTerminator = '|';
        private const char MessageTerminator = '\r';

        int _seq = -1;

        public sip2()
        {
        }

        public sip2(string hostname, int port) : this(hostname, port, "", "")
        {
        }

        public sip2(string hostname, int port, string AO, string AP)
        {
            this.hostname = hostname;
            this.port = port;
            this.AO = AO;
            this.AP = AP;
        }

        public void AddVariableField(string identifier, string value, bool optional = false)
        {
            if (optional && value == "")
            {
                return;
            }

            ValidateFieldValue("variable field identifier", identifier, FieldTerminator, TextEncoding);
            ValidateFieldValue(identifier, value, FieldTerminator, TextEncoding);
            messageBuilder.Append(identifier + value + FieldTerminator);
        }

        public void AddVariableField(string identifier, int value, bool optional = false)
        {
            AddVariableField(identifier, value.ToString(), optional);
        }

        public void AddFixedField(string value, int length)
        {
            AddFixedField(value, length, "fixed field");
        }

        private void AddFixedField(string value, int length, string field)
        {
            ValidateFieldValue(field, value, FieldTerminator, TextEncoding);
            if (value.Length > length)
            {
                throw new ArgumentException($"SIP {field} must fit in {length} characters.");
            }

            messageBuilder.Append(value.PadRight(length));
        }

        public static void ValidateFieldValue(string field, string value, char delimiter, Encoding encoding, string fixedHeaderCommand = null)
        {
            bool ContainsFraming(string text)
            {
                if (text.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
                {
                    return true;
                }

                // A custom separator does not end a field inside a known fixed-width ASCII header.
                return text.Contains(delimiter) && (delimiter == FieldTerminator || fixedHeaderCommand == null
                    || !Helpers.SipFixedFields.HasFixedFieldWidth(fixedHeaderCommand, text.Length) || !text.All(char.IsAscii));
            }

            // Legacy encodings can map a distinct character to a delimiter on the wire.
            if (!string.IsNullOrEmpty(value) && (ContainsFraming(value) || ContainsFraming(encoding.GetString(encoding.GetBytes(value)))))
            {
                throw new ArgumentException($"SIP {field} contains a reserved field separator, line break, or NUL character.");
            }
        }

        public void NewMessage(string code)
        {
            messageBuilder.Clear();
            ValidateFieldValue("command code", code, FieldTerminator, TextEncoding);
            messageBuilder.Append(code);
        }

        public void Connect() => ConnectAsync().GetAwaiter().GetResult();

        public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var deadline = StartDeadline(ConnectTimeout);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            Connection attempt;
            lock (connectionLock)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (connection != null)
                {
                    throw new InvalidOperationException("A SIP connection is already open or opening.");
                }

                connection = attempt = new Connection();
            }

            try
            {
                // The platform resolver may finish after cancellation. It owns only this attempt's socket.
                await attempt.Socket.ConnectAsync(hostname, port, cancellation.Token).AsTask()
                    .WaitAsync(cancellation.Token).ConfigureAwait(false);
                cancellation.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                Invalidate(attempt);
                cancellationToken.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested)
                {
                    var seconds = ConnectTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                    throw new TimeoutException($"Connection to {hostname}:{port} timed out ({seconds}-second deadline).", ex);
                }

                throw;
            }
        }

        public SipTransaction Login(string sipUsername, string sipPassword, string locationCode = "", string vendorProfile = "", string uidAlgorithm = "0", string pwdAlgorithm = "0")
        {
            ValidateAlgorithm(uidAlgorithm, nameof(uidAlgorithm));
            ValidateAlgorithm(pwdAlgorithm, nameof(pwdAlgorithm));
            this.VP = vendorProfile;
            this.CP = locationCode;
            NewMessage("93");
            AddFixedField(uidAlgorithm, 1);
            AddFixedField(pwdAlgorithm, 1);
            AddVariableField("CN", sipUsername);
            AddVariableField("CO", sipPassword);
            AddVariableField("CP", locationCode);
            AddVariableField("VP", VP, true);
            return SendMessage();
        }

        public SipTransaction EndSession(string patronBarcode, string patronPIN, string terminalPassword = "")
        {
            NewMessage("35");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddVariableField("AO", AO);
            AddVariableField("AA", patronBarcode);
            AddVariableField("AC", terminalPassword, true);
            AddVariableField("AD", patronPIN, true);

            return SendMessage();
        }

        public SipTransaction PatronStatus(string patronBarcode, string patronPIN, string terminalPassword = "", string languageCode = null)
        {
            NewMessage("23");
            AddFixedField(languageCode ?? language, 3, "language code");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddVariableField("AO", AO);
            AddVariableField("AA", patronBarcode);
            AddVariableField("AC", terminalPassword);
            AddVariableField("AD", patronPIN, true);

            return SendMessage();
        }

        public SipTransaction PatronInformation(string patronBarcode, string patronPIN, string type = "none", string BP = "1", string BQ = "5", string terminalPassword = "", string languageCode = null)
        {
            var summary = new Dictionary<string, string>();
            summary["none"] = "      ";
            summary["hold"] = "Y     ";
            summary["overdue"] = " Y    ";
            summary["charged"] = "  Y   ";
            summary["fine"] = "   Y  ";
            summary["recall"] = "    Y ";
            summary["unavail"] = "     Y";

            NewMessage("63");
            AddFixedField(languageCode ?? language, 3, "language code");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddFixedField(summary[type], 10);
            AddVariableField("AO", AO);
            AddVariableField("AA", patronBarcode);
            AddVariableField("AC", terminalPassword, true);
            AddVariableField("AD", patronPIN, true);
            AddVariableField("BP", BP, true);
            AddVariableField("BQ", BQ, true);

            return SendMessage();
        }

        public SipTransaction ItemCheckOut(string patronBarcode, string patronPIN, string itemBarcode, DateTime? dueDate = null, string renewalOk = "Y", string itemProperties = "", string feeAcknowledged = "N", string noBlock = "N", string cancel = "", string terminalPassword = "")
        {
            NewMessage("11");
            AddFixedField(renewalOk, 1, "renewal allowed flag");
            AddFixedField(noBlock, 1, "no-block flag");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddFixedField(dueDate.HasValue ? dueDate.Value.ToSipString() : "", 18);
            AddVariableField("AO", AO);
            AddVariableField("AA", patronBarcode);
            AddVariableField("AB", itemBarcode);
            AddVariableField("AC", terminalPassword);
            AddVariableField("AD", patronPIN);
            AddVariableField("CH", itemProperties, true);
            AddVariableField("BO", feeAcknowledged, true);
            AddVariableField("BI", cancel, true);

            return SendMessage();
        }

        public SipTransaction ItemInformation(string itemBarcode, string terminalPassword = "")
        {
            NewMessage("17");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddVariableField("AO", AO);
            AddVariableField("AB", itemBarcode);
            AddVariableField("AC", terminalPassword);

            return SendMessage();
        }

        public SipTransaction Renew(string patronBarcode, string patronPIN, DateTime? dueDate, string itemBarcode, string title = "", string itemProperties = "", string thirdPartyAllowed = "Y", string noBlock = "N", string feeAcknowledged = "", string terminalPassword = "")
        {
            NewMessage("29");
            AddFixedField(thirdPartyAllowed, 1, "third-party allowed flag");
            AddFixedField(noBlock, 1, "no-block flag");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddFixedField(dueDate.HasValue ? dueDate.Value.ToSipString() : "", 18);
            AddVariableField("AO", AO);
            AddVariableField("AA", patronBarcode);
            AddVariableField("AD", patronPIN, true);
            AddVariableField("AB", itemBarcode, true);
            AddVariableField("AJ", title, true);
            AddVariableField("AC", terminalPassword, true);
            AddVariableField("CH", itemProperties, true);
            AddVariableField("BO", feeAcknowledged, true);

            return SendMessage();
        }

        public SipTransaction RenewAll(string patronBarcode, string patronPIN, string feeAcknowledged = "", string terminalPassword = "")
        {
            NewMessage("65");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddVariableField("AO", AO);
            AddVariableField("AA", patronBarcode);
            AddVariableField("AD", patronPIN);
            AddVariableField("AC", terminalPassword, true);
            AddVariableField("BO", feeAcknowledged, true);

            return SendMessage();
        }

        public SipTransaction ItemCheckIn(string itemBarcode, DateTime? returnDate = null, string returnLocation = "", string itemProperties = "", string noBlock = "N", string cancel = "", string terminalPassword = "")
        {
            NewMessage("09");
            AddFixedField(noBlock, 1, "no-block flag");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddFixedField(returnDate.HasValue ? returnDate.Value.ToSipString() : DateTime.Now.ToSipString(), 18);
            AddVariableField("AP", returnLocation == "" ? AP : returnLocation);
            AddVariableField("AO", AO);
            AddVariableField("AB", itemBarcode);
            AddVariableField("AC", terminalPassword);
            AddVariableField("CH", itemProperties, true);
            AddVariableField("BI", cancel, true);

            return SendMessage();
        }

        public static bool TryParseFeeAmount(string value, string decimalSeparator, out decimal amount)
        {
            amount = 0;
            var parts = value?.Trim().Split(decimalSeparator, StringSplitOptions.None);
            if (parts == null || parts.Length > 2 || parts.Any(part => part.Length == 0 || !part.All(char.IsAsciiDigit)))
            {
                return false;
            }

            var whole = parts[0].TrimStart('0');
            var normalized = whole.Length == 0 ? "0" : whole;
            if (parts.Length == 2)
            {
                normalized += "." + parts[1];
            }

            // Decimal.TryParse can round excess digits. Require the exact entered precision.
            if (decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
                && parsed.ToString(CultureInfo.InvariantCulture) == normalized)
            {
                amount = parsed;
                return true;
            }

            return false;
        }

        public SipTransaction FeePaid(int feeType, int paymentType, decimal feeAmount, string patronBarcode, string patronPIN, string currencyType = "USD", string feeIdentifier = "", string transactionId = "", string terminalPassword = "")
        {
            ArgumentOutOfRangeException.ThrowIfNegative(feeAmount);
            NewMessage("37");
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddFixedField(feeType.ToString("00", CultureInfo.InvariantCulture), 2, "fee type");
            AddFixedField(paymentType.ToString("00", CultureInfo.InvariantCulture), 2, "payment type");
            AddFixedField(currencyType, 3, "currency code");
            AddVariableField("BV", feeAmount.ToString(CultureInfo.InvariantCulture));
            AddVariableField("AO", AO);
            AddVariableField("AA", patronBarcode);
            AddVariableField("AD", patronPIN, true);
            AddVariableField("AC", terminalPassword, true);
            AddVariableField("CG", feeIdentifier, true);
            AddVariableField("BK", transactionId, true);

            return SendMessage();
        }

        public SipTransaction NotificationUpdate(NoticeStatus status, DateTime deliveryDate, NoticeMedium medium, NotificationType noticeType, string patronBarcode, string itemBarcode, string comment = "", string terminalPassword = "")
        {
            NewMessage("43");
            AddFixedField(((int)status).ToString("00"), 2);
            AddFixedField(DateTime.Now.ToSipString(), 18);
            AddFixedField(deliveryDate.ToSipString(), 18);
            AddFixedField(((int)medium).ToString("000"), 3);
            AddFixedField(((int)noticeType).ToString("000"), 3);
            AddVariableField("AO", AO);
            AddVariableField("AA", patronBarcode);
            AddVariableField("AB", itemBarcode);
            AddVariableField("AC", terminalPassword);
            AddVariableField("DE", comment, true);
            return SendMessage();
        }

        public SipTransaction AcsStatus(string statusCode = "0", int maxPrintWidth = 100, string protocolVersion = "2.00")
        {
            if (statusCode is not ("0" or "1" or "2"))
            {
                throw new ArgumentException("Status code must be 0, 1 or 2.", nameof(statusCode));
            }

            if (maxPrintWidth is < 0 or > 999)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPrintWidth));
            }

            if (protocolVersion == null || protocolVersion.Length != 4 || protocolVersion[1] != '.' ||
                !new[] { protocolVersion[0], protocolVersion[2], protocolVersion[3] }.All(c => c is >= '0' and <= '9'))
            {
                throw new ArgumentException("Protocol version must use x.xx format.", nameof(protocolVersion));
            }

            NewMessage("99");
            AddFixedField(statusCode, 1);
            AddFixedField(maxPrintWidth.ToString("000", CultureInfo.InvariantCulture), 3);
            AddFixedField(protocolVersion, 4);
            return SendMessage();
        }

        private static void ValidateAlgorithm(string algorithm, string parameterName)
        {
            if (algorithm == null || algorithm.Length != 1 || algorithm[0] is < '!' or > '~' || algorithm[0] == '|')
            {
                throw new ArgumentException("An algorithm identifier must be one printable protocol character.", parameterName);
            }
        }

        public void Dispose()
        {
            Connection current;
            lock (connectionLock)
            {
                disposed = true;
                current = connection;
                connection = null;
            }

            current?.Socket.Dispose();
        }

        private void Invalidate(Connection current)
        {
            lock (connectionLock)
            {
                if (connection == current)
                {
                    connection = null;
                }
            }

            current.Socket.Dispose();
        }

        public bool IsConnected() => connection?.Socket.Connected == true;

        public SipTransaction Custom(string sipMessage) => Custom(sipMessage, CancellationToken.None);

        public SipTransaction Custom(string sipMessage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            messageBuilder.Clear();
            messageBuilder.Append(sipMessage);
            return SendMessageAsync(cancellationToken).GetAwaiter().GetResult();
        }

        public SipTransaction SendMessage() => SendMessageAsync(CancellationToken.None).GetAwaiter().GetResult();

        protected virtual async Task<SipTransaction> SendMessageAsync(CancellationToken cancellationToken)
        {
            var msg = BuildMessage();
            var watch = Stopwatch.StartNew();
            var current = connection;
            if (current == null)
            {
                return Failed("The SIP connection is closed. Reconnect before sending another command.");
            }

            using var deadline = StartDeadline(TransactionTimeout);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var phase = "sending the request";
            try
            {
                var stream = current.Socket.GetStream();
                var encoding = TextEncoding;
                ReadOnlyMemory<byte> request = encoding.GetBytes(msg);
                while (!request.IsEmpty)
                {
                    var sent = await current.Socket.Client.SendAsync(request, SocketFlags.None, cancellation.Token).ConfigureAwait(false);
                    if (sent == 0)
                    {
                        throw new IOException("The SIP server closed the connection while sending the request.");
                    }

                    request = request[sent..];
                }

                phase = "receiving a complete response";
                var (response, checksumPrefixSum) = await current.Reader.ReadAsync(stream, encoding, cancellation.Token).ConfigureAwait(false);
                cancellation.Token.ThrowIfCancellationRequested();
                return new SipTransaction
                {
                    Message = msg,
                    Response = response,
                    ResponseTime = watch.ElapsedMilliseconds,
                    ChecksumStatus = ValidateResponseChecksum
                        ? GetChecksumStatus(response, encoding, checksumPrefixSum)
                        : SipChecksumStatus.NotChecked
                };
            }
            catch (Exception ex) when (cancellation.IsCancellationRequested)
            {
                Invalidate(current);
                cancellationToken.ThrowIfCancellationRequested();
                var seconds = TransactionTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                throw new TimeoutException($"The SIP transaction timed out while {phase} ({seconds}-second deadline).", ex);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or DecoderFallbackException)
            {
                Invalidate(current);
                return Failed(ex.Message);
            }

            SipTransaction Failed(string error) => new()
            {
                Message = msg,
                Response = string.Empty,
                ResponseTime = watch.ElapsedMilliseconds,
                ConnectionReset = true,
                TransportError = error
            };
        }

        private static CancellationTokenSource StartDeadline(TimeSpan timeout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.FromMilliseconds(1));
            return new CancellationTokenSource(timeout);
        }

        public bool CheckChecksum(string response) => GetChecksumStatus(response, TextEncoding) == SipChecksumStatus.Valid;

        private static SipChecksumStatus GetChecksumStatus(string response, Encoding encoding, int? checksumPrefixSum = null)
        {
            var body = response.AsSpan().Trim("\r\n");
            var marker = body.LastIndexOf("AZ", StringComparison.Ordinal);
            if (marker < 2 || marker <= body.LastIndexOf('|'))
            {
                return SipChecksumStatus.Missing;
            }

            if (marker != body.Length - 6)
            {
                return SipChecksumStatus.Invalid;
            }

            var expected = checksumPrefixSum is int sum ? FormatChecksum(sum) : CalculateChecksum(body[..^4].ToString(), encoding);
            return body[^4..].Equals(expected, StringComparison.OrdinalIgnoreCase)
                ? SipChecksumStatus.Valid : SipChecksumStatus.Invalid;
        }

        public string BuildMessage()
        {
            messageBuilder.Append("AY" + GetSeqNumber());
            messageBuilder.Append("AZ");
            messageBuilder.Append(CalculateChecksum(messageBuilder.ToString(), TextEncoding));
            messageBuilder.Append(MessageTerminator);
            var msg = messageBuilder.ToString();
            return msg;
        }

        public static string CalculateChecksum(string msg)
        {
            return CalculateChecksum(msg, Encoding.UTF8);
        }

        public static string CalculateChecksum(string msg, Encoding encoding)
        {
            int checksum = 0;
            foreach (byte value in encoding.GetBytes(msg))
            {
                checksum = (checksum + value) & 0xFFFF;
            }
            return FormatChecksum(checksum);
        }

        private static string FormatChecksum(int byteSum) => ((-byteSum) & 0xFFFF).ToString("X4");

        public int GetSeqNumber()
        {
            _seq = _seq == 9 ? 0 : ++_seq;
            return _seq;
        }
    }

    public class SocketDisconnectedException : Exception
    {
    }
}
