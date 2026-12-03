using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Clc.Sip.Desktop.Models;

namespace Clc.Sip.Desktop.Services;

public sealed class SipSession : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly TimeSpan timeout;
    private readonly TimeSpan connectTimeout;
    private readonly Func<sip2, CancellationToken, Task> connect;
    private readonly object stateLock = new();
    private SessionConnection? client;
    private SessionConnection? transmitting;
    private bool disposed;

    private const string ReconnectRequired = "The connection has changed. Reconnect to the selected server and port before executing a command.";

    private sealed class SessionConnection(SipSession session, DnsEndPoint target, string ao, string ap)
        : sip2(target.Host, target.Port, ao, ap)
    {
        public DnsEndPoint Target { get; } = target;
        public bool Established { get; set; }
        public string Display => $"{Target.Host}:{Target.Port}";
        public bool Matches(SessionFields fields) => TryGetPort(fields.Port, out var port) && port == Target.Port
            && string.Equals(Target.Host, NormalizeHost(fields.Server), StringComparison.OrdinalIgnoreCase);

        protected override Task<SipTransaction> SendMessageAsync(CancellationToken cancellationToken)
        {
            lock (session.stateLock)
            {
                if (session.client != this) { throw new InvalidOperationException(ReconnectRequired); }
                session.transmitting = this;
                // Start the socket write under the same lock as retirement. The response can finish after an edit.
                return base.SendMessageAsync(cancellationToken);
            }
        }
    }

    public bool IsConnected
    {
        get { lock (stateLock) { return client is { Established: true } && client.IsConnected(); } }
    }

    public string Endpoint
    {
        get { lock (stateLock) { return client is { Established: true } ? client.Display : ""; } }
    }

    public SipSession(TimeSpan? timeout = null, TimeSpan? connectTimeout = null)
        : this((connection, cancellation) => connection.ConnectAsync(cancellation).AsTask(), timeout, connectTimeout) { }

    internal SipSession(Func<sip2, CancellationToken, Task> connect, TimeSpan? timeout = null, TimeSpan? connectTimeout = null)
    {
        this.connect = connect;
        this.timeout = timeout ?? TimeSpan.FromSeconds(30);
        this.connectTimeout = connectTimeout ?? TimeSpan.FromMinutes(2);
    }

    public async Task ConnectAsync(SessionFields fields, string encoding, bool checkChecksum, CancellationToken cancellationToken = default)
    {
        SessionConnection connection;
        CancellationToken shutdown;
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            DisconnectLocked();
            if (string.IsNullOrWhiteSpace(fields.Server))
            {
                throw new CommandValidationException(nameof(SessionFields.Server), "Server is required.");
            }
            var host = NormalizeHost(fields.Server) ?? throw new CommandValidationException(nameof(SessionFields.Server),
                "Enter a valid server name or IP address. Put the port in the Port field.");
            if (!TryGetPort(fields.Port, out var port))
            {
                throw new CommandValidationException(nameof(SessionFields.Port), "Port must be a number between 1 and 65535.");
            }
            connection = new(this, new DnsEndPoint(host, port), fields.Ao, fields.Ap)
            {
                TextEncoding = Encoding.GetEncoding(encoding),
                ValidateResponseChecksum = checkChecksum,
                ConnectTimeout = connectTimeout,
                TransactionTimeout = timeout
            };
            client = connection;
            shutdown = lifetime.Token;
        }
        var endpoint = connection.Display;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown, cancellationToken);
        cancellation.CancelAfter(connectTimeout);
        try
        {
            await gate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                // Bound the entire attempt, including DNS, even if a connector is slow to acknowledge cancellation.
                await connect(connection, cancellation.Token).WaitAsync(cancellation.Token).ConfigureAwait(false);
                lock (stateLock)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (client != connection) { throw new OperationCanceledException("The connection attempt is no longer current."); }
                    connection.Established = true;
                }
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (cancellation.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (shutdown.IsCancellationRequested)
            {
                throw new OperationCanceledException("The connection attempt was cancelled.", ex, cancellation.Token);
            }
            throw new TimeoutException($"Connection to {endpoint} timed out after {connectTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} seconds. Check the server and port, then try again.", ex);
        }
        catch (SocketException ex)
        {
            var message = ex.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => $"Could not resolve server '{connection.Target.Host}'. Check the server name or use its IP address.",
                SocketError.ConnectionRefused => $"The server refused the connection to {endpoint}. Check the port and that the SIP service is running.",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable => $"Cannot reach {endpoint}. Check your network or VPN connection.",
                SocketError.TimedOut => $"Connection to {endpoint} timed out. Check the server and port, then try again.",
                _ => $"Could not connect to {endpoint}: {ex.Message}"
            };
            throw new IOException(message, ex);
        }
        finally
        {
            lock (stateLock)
            {
                if (client == connection && !connection.Established) { DisconnectLocked(); }
            }
        }
    }

    private static bool TryGetPort(string? text, out int port) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    private static string? NormalizeHost(string? value)
    {
        var host = value?.Trim();
        if (string.IsNullOrEmpty(host)) { return null; }
        // IPAddress.TryParse accepts a bracketed endpoint and discards its port.
        if (host[0] == '[' && host.IndexOf(']') != host.Length - 1) { return null; }
        if (IPAddress.TryParse(host, out var address)) { return address.ToString(); }
        if (Ascii.IsValid(host)) { return host; }
        try
        {
            var dnsName = new IdnMapping().GetAscii(host);
            // IDN mapping can turn full-width separators into an embedded port.
            return dnsName.Contains(':') ? null : dnsName;
        }
        catch (ArgumentException) { return null; }
    }

    internal bool InvalidateIfEndpointChanged(SessionFields fields, out bool wasEstablished)
    {
        lock (stateLock)
        {
            wasEstablished = false;
            if (client == null || client.Matches(fields)) { return false; }
            wasEstablished = client.Established;
            DisconnectLocked();
            return true;
        }
    }

    public async Task<SipTransaction> ExecuteAsync(SipCommand command, SessionFields fields, CommandFields inputs,
        string encoding, bool checkChecksum)
    {
        SessionConnection? connection;
        CancellationToken cancellationToken;
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            connection = client is { Established: true } ? client : null;
            cancellationToken = lifetime.Token;
        }
        fields = fields.Copy();
        var options = (inputs.Options ?? CommandOptions.Create(command)).Copy();
        inputs = inputs with { Options = options };
        Validate(command, fields, inputs, out var amount);
        var usesDate = command is SipCommand.Checkout or SipCommand.Checkin or SipCommand.Renew or SipCommand.NoticeUpdate;
        var date = usesDate && options.UseDate ? DateTime.ParseExact(options.DateText, CommandOptions.DateFormat, CultureInfo.InvariantCulture) : (DateTime?)null;
        var textEncoding = Encoding.GetEncoding(encoding);
        if (connection == null)
        {
            throw new InvalidOperationException("Connect before executing a command.");
        }
        await gate.WaitAsync(cancellationToken);
        try
        {
            lock (stateLock)
            {
                if (client != connection || !connection.Matches(fields)) { throw new InvalidOperationException(ReconnectRequired); }
                if (!connection.IsConnected()) { throw new InvalidOperationException("Connect before executing a command."); }
            }

            connection.AO = fields.Ao;
            connection.AP = fields.Ap;
            connection.TextEncoding = textEncoding;
            connection.ValidateResponseChecksum = checkChecksum;
            var transaction = await Task.Run(() => command switch
            {
                SipCommand.Checkout => connection.ItemCheckOut(fields.PatronBarcode, fields.PatronPin, fields.ItemBarcode, date,
                    Flag(options.RenewalAllowed), options.ItemProperties, options.FeeAcknowledged, Flag(options.NoBlock), options.Cancel, options.TerminalPassword),
                SipCommand.Checkin => connection.ItemCheckIn(fields.ItemBarcode, date, options.ReturnLocation, options.ItemProperties,
                    Flag(options.NoBlock), options.Cancel, options.TerminalPassword),
                SipCommand.Renew => connection.Renew(fields.PatronBarcode, fields.PatronPin, date, options.IncludeItemBarcode ? fields.ItemBarcode : "",
                    options.TitleIdentifier, options.ItemProperties, Flag(options.ThirdPartyAllowed), Flag(options.NoBlock), options.FeeAcknowledged, options.TerminalPassword),
                SipCommand.RenewAll => connection.RenewAll(fields.PatronBarcode, fields.PatronPin, options.FeeAcknowledged, options.TerminalPassword),
                SipCommand.ItemInformation => connection.ItemInformation(fields.ItemBarcode, options.TerminalPassword),
                SipCommand.PatronInformation => connection.PatronInformation(fields.PatronBarcode, fields.PatronPin, inputs.Summary,
                    fields.Bp.Trim(), fields.Bq.Trim(), options.TerminalPassword, options.LanguageCode.Trim()),
                SipCommand.PatronStatus => connection.PatronStatus(fields.PatronBarcode, fields.PatronPin, options.TerminalPassword, options.LanguageCode.Trim()),
                SipCommand.EndSession => connection.EndSession(fields.PatronBarcode, fields.PatronPin, options.TerminalPassword),
                SipCommand.FeePaid => connection.FeePaid(int.Parse(inputs.FeeType), int.Parse(inputs.PaymentType),
                    amount, fields.PatronBarcode, fields.PatronPin, options.Currency.Trim().ToUpperInvariant(),
                    inputs.FeeIdentifier, inputs.TransactionId, options.TerminalPassword),
                SipCommand.NoticeUpdate => connection.NotificationUpdate(inputs.NoticeStatus, date ?? DateTime.Now,
                    inputs.NoticeMedium, inputs.NoticeType, fields.PatronBarcode, fields.ItemBarcode, inputs.NoticeComment, options.TerminalPassword),
                SipCommand.Login => connection.Login(fields.Username, fields.Password, fields.LocationCode, fields.VendorProfile, options.UidAlgorithm, options.PwdAlgorithm),
                SipCommand.AcsStatus => connection.AcsStatus(options.AcsStatus, int.Parse(options.PrintWidth.Trim(), CultureInfo.InvariantCulture), options.ProtocolVersion.Trim()),
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (transaction.ConnectionReset)
            {
                lock (stateLock) { if (client == connection) { DisconnectLocked(); } }
            }

            return transaction;
        }
        finally
        {
            lock (stateLock)
            {
                transmitting = null;
                if (client != connection) { connection.Dispose(); }
                else if (!connection.IsConnected()) { DisconnectLocked(); }
            }
            gate.Release();
        }
    }

    public static void Validate(SipCommand command, SessionFields fields, CommandFields inputs) => Validate(command, fields, inputs, out _);

    private static void Validate(SipCommand command, SessionFields fields, CommandFields inputs, out decimal amount)
    {
        amount = 0;
        var options = inputs.Options ?? CommandOptions.Create(command);
        if (command is SipCommand.Checkout or SipCommand.Checkin or SipCommand.Renew or SipCommand.NoticeUpdate
            && options.UseDate && !DateTime.TryParseExact(options.DateText, CommandOptions.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new CommandValidationException(nameof(CommandOptions.DateText), "Enter a valid date/time (yyyy-MM-dd HH:mm:ss), or uncheck the date override.");
        }
        if (command is SipCommand.PatronInformation or SipCommand.PatronStatus
            && (options.LanguageCode.Trim().Length != 3 || !options.LanguageCode.Trim().All(char.IsAsciiDigit)))
        {
            throw new CommandValidationException(nameof(CommandOptions.LanguageCode), "Language must be a three-digit SIP code, such as 000.");
        }
        if (command == SipCommand.PatronInformation)
        {
            var start = Range(fields.Bp, nameof(SessionFields.Bp));
            var end = Range(fields.Bq, nameof(SessionFields.Bq));
            if (start.HasValue && end.HasValue && start > end)
            {
                throw new CommandValidationException(nameof(SessionFields.Bq), "End item must be greater than or equal to start item.");
            }
        }
        if (options.FeeAcknowledged is not ("" or "N" or "Y") || options.Cancel is not ("" or "N" or "Y"))
        {
            throw new ArgumentException("Optional flags must be omitted, N or Y.");
        }
        if (command == SipCommand.FeePaid)
        {
            if (!int.TryParse(inputs.FeeType.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var fee) || fee is < 0 or > 99)
            {
                throw new CommandValidationException(nameof(CommandFields.FeeType), "Fee type must be a number between 0 and 99.");
            }

            if (!int.TryParse(inputs.PaymentType.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var payment) || payment is < 0 or > 99)
            {
                throw new CommandValidationException(nameof(CommandFields.PaymentType), "Payment type must be a number between 0 and 99.");
            }

            var format = CultureInfo.CurrentCulture.NumberFormat;
            var separator = format.NumberDecimalSeparator;
            if (separator == format.NumberGroupSeparator && inputs.Amount?.Contains(separator, StringComparison.Ordinal) == true)
            {
                throw new CommandValidationException(nameof(CommandFields.Amount),
                    "Enter a whole payment amount or set different decimal and grouping separators in your region settings.");
            }
            if (!sip2.TryParseFeeAmount(inputs.Amount, separator, out amount))
            {
                throw new CommandValidationException(nameof(CommandFields.Amount),
                    $"Enter a non-negative payment amount with digits and an optional '{separator}' decimal separator, without grouping, signs, or currency symbols. The amount must fit exactly in decimal precision and range.");
            }
            var currency = options.Currency.Trim().ToUpperInvariant();
            if (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))
            {
                throw new CommandValidationException(nameof(CommandOptions.Currency), "Currency must be a three-letter code, such as USD.");
            }
        }
        if (command == SipCommand.PatronInformation && !SummaryChoice.All.Any(s => s.Key == inputs.Summary))
        {
            throw new ArgumentException("Choose a patron summary.");
        }
        if (command == SipCommand.Login)
        {
            foreach (var (name, value) in new[] { (nameof(options.UidAlgorithm), options.UidAlgorithm), (nameof(options.PwdAlgorithm), options.PwdAlgorithm) })
            {
                if (value.Length != 1 || value[0] is < '!' or > '~' || value[0] == '|')
                {
                    throw new CommandValidationException(name, "Algorithm identifiers must be one printable protocol character; use 0 for plain text.");
                }
            }
        }
        if (command == SipCommand.AcsStatus)
        {
            if (options.AcsStatus is not ("0" or "1" or "2")) { throw new CommandValidationException(nameof(options.AcsStatus), "Choose a self-check status."); }
            if (!int.TryParse(options.PrintWidth.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width is < 0 or > 999)
            {
                throw new CommandValidationException(nameof(options.PrintWidth), "Maximum print width must be between 0 and 999.");
            }
            var version = options.ProtocolVersion.Trim();
            if (version.Length != 4 || version[1] != '.' || !new[] { version[0], version[2], version[3] }.All(char.IsAsciiDigit))
            {
                throw new CommandValidationException(nameof(options.ProtocolVersion), "Protocol version must use x.xx format, such as 2.00.");
            }
        }
    }

    private static string Flag(bool value) => value ? "Y" : "N";

    private static int? Range(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) { return null; }
        if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0) { return number; }
        throw new CommandValidationException(field, "Item ranges must be positive numbers, or blank to omit the field.");
    }

    public void Disconnect()
    {
        lock (stateLock) { DisconnectLocked(); }
    }

    private void DisconnectLocked()
    {
        if (client != transmitting) { client?.Dispose(); }
        client = null;
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (disposed) { return; }
            disposed = true;
            lifetime.Cancel();
            DisconnectLocked();
            transmitting?.Dispose();
            lifetime.Dispose();
        }
    }
}
