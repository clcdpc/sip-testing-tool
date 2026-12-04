using System.Net;
using System.Net.Sockets;
using System.Text;
using Clc.Sip.Helpers;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Clc.Sip.MockServer.Tests;

internal static class Fixture
{
    internal const string Date = "20261020    121500";
    internal const string Status = "9901002.00";
    internal const string Login = "9300CNdemo|COdemo|CPMAIN|";
    internal const string PatronBarcode = "10000000000001";
    internal const string ItemBarcode = "20000000000001";
    internal static readonly DateTime Now = new(2026, 10, 20, 12, 15, 0);
    internal static readonly ServerOptions EphemeralPorts = new() { StandardPort = 0, PolarisPort = 0 };

    internal static SipMockServer Start(ServerOptions? options = null, TextWriter? log = null, CancellationToken token = default,
        TimeProvider? clock = null) =>
        new(options ?? EphemeralPorts, clock ?? new TestClock(), log, token);

    internal static sip2 Connect(SipMockServer server, SipProfile profile = SipProfile.Standard)
    {
        var client = new sip2("127.0.0.1", server.Ports[profile], "DEMO", "MAIN")
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            TransactionTimeout = TimeSpan.FromSeconds(5)
        };
        client.Connect();
        return client;
    }

    internal static string Reply(SipTransaction transaction, string prefix)
    {
        Assert.IsFalse(transaction.ConnectionReset, transaction.TransportError);
        Assert.AreEqual(SipChecksumStatus.Valid, transaction.ChecksumStatus, transaction.Response);
        StringAssert.StartsWith(transaction.Response, prefix);
        return transaction.Response;
    }

    internal static SipLogDetail[] Fields(string response, string id) => SipLogFields.DescribeMessage(response).Fields
        .Where(field => field.Name.StartsWith(id + " · ", StringComparison.Ordinal)).ToArray();

    internal static string Field(string response, string id) => Fields(response, id).Single().Value;

    internal sealed class TestClock(TimeZoneInfo? zone = null) : TimeProvider
    {
        internal DateTime Current { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => new(Current, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => zone ?? TimeZoneInfo.Utc;
    }
}

internal sealed class WireClient : IDisposable
{
    private readonly TcpClient client = new();
    private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(12));
    private readonly Encoding encoding;
    private StreamReader reader = null!;

    internal WireClient(int port, Encoding? encoding = null)
    {
        this.encoding = encoding ?? Encoding.UTF8;
        try
        {
            client.ConnectAsync(IPAddress.Loopback, port, deadline.Token).AsTask().GetAwaiter().GetResult();
            reader = new StreamReader(client.GetStream(), this.encoding, detectEncodingFromByteOrderMarks: false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal byte[] Bytes(string message) => encoding.GetBytes(message);
    internal Task WriteAsync(string message) => WriteAsync(Bytes(message));
    internal Task WriteAsync(ReadOnlyMemory<byte> bytes) => client.GetStream().WriteAsync(bytes, deadline.Token).AsTask();

    internal async Task<string?> ReadAsync()
    {
        var text = new StringBuilder();
        var next = new char[1];
        while (await reader.ReadAsync(next.AsMemory(), deadline.Token) != 0)
        {
            if (next[0] == '\r')
            {
                return text.ToString();
            }
            text.Append(next[0]);
        }
        return text.Length == 0 ? null : throw new EndOfStreamException(text.ToString());
    }

    internal string Frame(string body, int? sequence)
    {
        var trailer = sequence is null ? "AZ" : $"AY{sequence}AZ";
        return $"{body}{trailer}{(65536 - Bytes(body + trailer).Sum(value => (int)value)) & 65535:X4}\r";
    }

    public void Dispose()
    {
        reader?.Dispose();
        client.Dispose();
        deadline.Dispose();
    }
}
