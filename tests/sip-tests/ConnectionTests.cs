using System.Net;
using System.Net.Sockets;
using System.Text;
using Clc.Sip;
using Clc.Sip.Tests.TestSupport;

namespace Clc.Sip.Tests;

[TestClass]
[TestCategory("Regression")]
public sealed class ConnectionTests
{
    [TestMethod]
    public async Task AsyncConnectHonorsAPreCancelledToken()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var sip = new sip2("127.0.0.1", 5002);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await sip.ConnectAsync(cancellation.Token));
        Assert.IsFalse(sip.IsConnected());
    }

    [TestMethod(DisplayName = "ACS Status over TCP")]
    public void AcsStatusExchangesRequestAndResponseOverTcp()
    {
        var (txn, request) = Exchange("98YAY0AZFDD1\r");
        Assert.AreEqual("9901002.00AY0AZFCA8\r", request);
        Assert.AreEqual("98YAY0AZFDD1\r", txn.Response);
        Assert.IsFalse(txn.ConnectionReset);
        Assert.IsTrue(txn.ChecksumValid);
    }

    [TestMethod(DisplayName = "Peer closes connection")]
    public void PeerClosingConnectionReturnsResetTransaction()
    {
        var (txn, _) = Exchange(null);
        Assert.IsTrue(txn.ConnectionReset);
        Assert.IsFalse(txn.ChecksumValid);
        Assert.AreEqual("", txn.Response);
    }

    [TestMethod]
    public void ClosingAfterAChecksummedPrefixRejectsTheIncompleteResponse()
    {
        var (transaction, _) = Exchange("98YAY0AZFDD1");

        Assert.IsTrue(transaction.ConnectionReset);
        Assert.IsFalse(transaction.ChecksumValid);
        Assert.AreEqual(string.Empty, transaction.Response);
        StringAssert.Contains(transaction.TransportError, "before sending a complete response");
    }

    [TestMethod(DisplayName = "Peer resets connection")]
    public void PeerResettingConnectionReturnsResetTransaction()
    {
        var (txn, _) = Exchange(null, reset: true);
        Assert.IsTrue(txn.ConnectionReset);
        Assert.IsFalse(txn.ChecksumValid);
    }

    [TestMethod(DisplayName = "Checksum setting is honored")]
    public void ResponseChecksumValidationCanBeDisabled()
    {
        Assert.IsFalse(Exchange("98YAY0AZ0000\r").Transaction.ChecksumValid);
        Assert.IsTrue(Exchange("98YAY0AZ0000\r", sip => sip.ValidateResponseChecksum = false).Transaction.ChecksumValid);
    }

    [TestMethod(DisplayName = "Encoding setting is honored over TCP")]
    public void RequestsAndResponsesUseConfiguredEncoding()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(() =>
        {
            using var peer = listener.AcceptTcpClient();
            var request = SipRequest.ReadFrom(peer, Encoding.Latin1);
            peer.GetStream().Write(Encoding.Latin1.GetBytes("98\u00e9AY0AZ0000\r"));
            return request;
        });
        using var sip = new sip2("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)
        {
            TextEncoding = Encoding.Latin1,
            ValidateResponseChecksum = false
        };
        sip.Connect();
        var txn = sip.Custom("AB\u00e9");
        Assert.AreEqual("AB\u00e9AY0AZFD2F\r", server.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult());
        Assert.AreEqual("98\u00e9AY0AZ0000\r", txn.Response);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OneDeadlineAppliesToSilentAndDrippingServers(bool drip)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        listener.Start();
        using var sip = new sip2("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)
        {
            TransactionTimeout = TimeSpan.FromSeconds(1)
        };
        await sip.ConnectAsync(deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        var transaction = Task.Run(() => sip.Custom("99", deadline.Token));
        _ = SipRequest.ReadFrom(peer);

        using var stopDrip = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var writes = 0;
        var producer = drip ? WritePartialResponse() : Task.CompletedTask;
        try
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(() => transaction.WaitAsync(deadline.Token));
            StringAssert.Contains(error.Message, "receiving a complete response");
            Assert.IsFalse(sip.IsConnected());
        }
        finally
        {
            await stopDrip.CancelAsync();
            await producer;
        }
        if (drip)
        {
            Assert.IsTrue(writes >= 2, "The deadline expired before the server sent multiple fragments.");
        }

        async Task WritePartialResponse()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(30));
            byte[] fragment = [(byte)'A'];
            try
            {
                do
                {
                    await peer.GetStream().WriteAsync(fragment, stopDrip.Token);
                    writes++;
                } while (await timer.WaitForNextTickAsync(stopDrip.Token));
            }
            catch (OperationCanceledException) when (stopDrip.IsCancellationRequested) { }
            catch (IOException) { } // The client closes the socket when its deadline expires.
        }
    }

    [TestMethod]
    public async Task CancellationWhileOnTheWireClosesTheConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        listener.Start();
        using var sip = new sip2("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        await sip.ConnectAsync(deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        var transaction = Task.Run(() => sip.Custom("99", cancellation.Token));
        StringAssert.StartsWith(SipRequest.ReadFrom(peer), "99");
        await cancellation.CancelAsync();

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => transaction.WaitAsync(deadline.Token));
        Assert.AreEqual(cancellation.Token, error.CancellationToken);
        Assert.IsFalse(sip.IsConnected());
        Assert.AreEqual(0, await peer.GetStream().ReadAsync(new byte[1], deadline.Token));
    }

    [TestMethod]
    public async Task ReconnectingAfterATimeoutCannotConsumeTheOldResponse()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        listener.Start();
        using var sip = new sip2("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port)
        {
            TransactionTimeout = TimeSpan.FromSeconds(1)
        };
        await sip.ConnectAsync(deadline.Token);
        using var oldPeer = await listener.AcceptTcpClientAsync(deadline.Token);
        var stream = oldPeer.GetStream();
        var first = Task.Run(() => sip.Custom("99", deadline.Token));
        StringAssert.StartsWith(SipRequest.ReadFrom(oldPeer), "99");
        await stream.WriteAsync("98OLDAY0AZ0000"u8.ToArray(), deadline.Token);
        await Assert.ThrowsAsync<TimeoutException>(() => first.WaitAsync(deadline.Token));
        Assert.IsFalse(sip.IsConnected());
        Assert.IsTrue(sip.AcsStatus().ConnectionReset);
        Assert.AreEqual(0, await stream.ReadAsync(new byte[1], deadline.Token), "The old socket must close without replaying a request.");

        await sip.ConnectAsync(deadline.Token);
        using var newPeer = await listener.AcceptTcpClientAsync(deadline.Token);
        var second = Task.Run(() => sip.Custom("99", deadline.Token));
        StringAssert.StartsWith(SipRequest.ReadFrom(newPeer), "99");
        try
        {
            await stream.WriteAsync("\r98OLD\r"u8.ToArray(), deadline.Token);
        }
        catch (IOException) { } // The late bytes belong to the closed connection.
        await newPeer.GetStream().WriteAsync("98YAY0AZFDD1\r"u8.ToArray(), deadline.Token);

        var result = await second.WaitAsync(deadline.Token);
        Assert.AreEqual("98YAY0AZFDD1\r", result.Response);
        Assert.IsTrue(result.ChecksumValid);
    }

    private static (SipTransaction Transaction, string Request) Exchange(string response, Action<sip2> configure = null, bool reset = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(() =>
        {
            using var peer = listener.AcceptTcpClient();
            var request = SipRequest.ReadFrom(peer);
            if (reset)
            {
                peer.LingerState = new LingerOption(true, 0);
            }

            if (response != null)
            {
                peer.GetStream().Write(Encoding.UTF8.GetBytes(response));
            }

            return request;
        });
        using var sip = new sip2("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        configure?.Invoke(sip);
        sip.Connect();
        var transaction = sip.AcsStatus();
        return (transaction, server.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult());
    }
}
