using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Clc.Sip.Helpers;
using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class ProtocolTests
{
    [TestMethod]
    public async Task KnownChecksumAndResponseAcrossFragmentedAndPipelinedRequests()
    {
        await using var server = Start();
        using var wire = new WireClient(server.Ports[SipProfile.Standard]);
        await wire.WriteAsync("9901");
        await wire.WriteAsync("002.00AY0AZFC");
        await wire.WriteAsync("A8\r");
        const string status = "98YYYYNY15000320261020    1215002.00AODEMO|AMFernwater Library|BXYYYNYYYYYYYNNNYY|ANMAIN|AFACS status returned.|AY0AZDC23";
        Assert.AreEqual(status, await wire.ReadAsync());

        // LF arrives after the first response. Both following requests fit in one write.
        await wire.WriteAsync("\n" + wire.Frame(Login, 1) + "\n" + wire.Frame(Status, 2));
        Assert.AreEqual(wire.Frame("941", 1).TrimEnd('\r'), await wire.ReadAsync());
        Assert.AreEqual(wire.Frame(status[..^9], 2).TrimEnd('\r'), await wire.ReadAsync());

        var flags = Fields(status, "BX").Single().Children!;
        Assert.HasCount(16, flags);
        CollectionAssert.AreEqual(new[] { 3, 11, 12, 13 }, Enumerable.Range(0, 16).Where(i => flags[i].Value == "N").ToArray());
        Assert.AreEqual("2.00", SipLogFields.DescribeMessage(status).Fields.Single(field => field.Name == "Protocol version").Value);
    }

    [TestMethod]
    public async Task ChecksumsSequencesAndReplayAreValidatedBeforeChanges()
    {
        await using var server = Start();
        using var wire = new WireClient(server.Ports[SipProfile.Standard]);
        await wire.WriteAsync(wire.Frame(Login, 9));
        StringAssert.StartsWith(await wire.ReadAsync(), "941AY9AZ");
        await wire.WriteAsync(wire.Frame("9300CNother-user|COother-password|", 9));
        Assert.AreEqual("96AZFEF6", await wire.ReadAsync());
        await wire.WriteAsync(wire.Frame(Login, 9));
        StringAssert.StartsWith(await wire.ReadAsync(), "941AY9AZ");

        var checkout = $"11YN{Date}{new string(' ', 18)}AODEMO|AA{PatronBarcode}|AB{ItemBarcode}|AD1234|";
        await wire.WriteAsync(checkout + "AY0AZ0000\r");
        Assert.AreEqual("96AZFEF6", await wire.ReadAsync());
        await wire.WriteAsync(wire.Frame("97", 0));
        Assert.AreEqual("96AZFEF6", await wire.ReadAsync());
        await wire.WriteAsync("97AZFEF5\r");
        Assert.AreEqual("96AZFEF6", await wire.ReadAsync());
        await wire.WriteAsync(wire.Frame(checkout, 1));
        Assert.AreEqual("96AZFEF6", await wire.ReadAsync());

        var request = wire.Frame(checkout, 0);
        await wire.WriteAsync(request);
        var result = await wire.ReadAsync();
        StringAssert.StartsWith(result, "121NNY");
        StringAssert.Contains(result, "AY0AZ");
        await wire.WriteAsync(request);
        Assert.AreEqual(result, await wire.ReadAsync(), "Exact retries must not turn a checkout into a renewal.");
        await wire.WriteAsync("97AZFEF5\r");
        Assert.AreEqual(result, await wire.ReadAsync());

        await wire.WriteAsync(checkout + "\r");
        Assert.AreEqual("96AZFEF6", await wire.ReadAsync(), "An established session must not silently stop checking checksums.");
        await wire.WriteAsync(wire.Frame(Status, 1));
        StringAssert.Contains(await wire.ReadAsync(), "AY1AZ");

        using var client = Connect(server);
        Reply(client.Login("demo", "demo"), "941");
        Reply(client.Renew(PatronBarcode, "1234", null, ItemBarcode), "301Y");
    }

    [TestMethod]
    public async Task UncheckedTrafficAndUnsupportedCommandsKeepTheConnectionSynchronized()
    {
        await using var server = Start();
        const string notice = "4301" + Date + Date + "004003AODEMO|AA" + PatronBarcode + "|AB" + ItemBarcode + "|";
        foreach (var profile in server.Ports.Keys)
        {
            using var wire = new WireClient(server.Ports[profile]);
            await wire.WriteAsync("41opaque extension request|\r" + Status + "\r" + Login + "\r");
            var status = await wire.ReadAsync();
            StringAssert.StartsWith(status, "98YYYYNY");
            Assert.DoesNotContain("AY", status!);
            Assert.AreEqual("941", await wire.ReadAsync());

            // Only the Polaris port has a reply for 43. The following status verifies the stream is still aligned.
            await wire.WriteAsync(notice + "\r" + Status + "\r");
            if (profile == SipProfile.Polaris)
            {
                Assert.AreEqual($"44YAODEMO|AA{PatronBarcode}|AB{ItemBarcode}|", await wire.ReadAsync());
            }
            StringAssert.StartsWith(await wire.ReadAsync(), "98");
        }
    }

    [TestMethod]
    [DataRow("utf-8", "^")]
    [DataRow("iso-8859-1", ";")]
    [DataRow("windows-1252", "~")]
    [DataRow("utf-16", "|")]
    [DataRow("utf-16BE", "^")]
    [DataRow("us-ascii", "|")]
    public async Task EncodingsAndSeparatorsKeepTaggedFieldsAndByteChecksumsIntact(string encoding, string separator)
    {
        var options = ServerOptions.Parse(["--profile", "standard", "--encoding", encoding, "--delimiter", separator]) with { StandardPort = 0 };
        await using var server = Start(options);
        using var wire = new WireClient(server.Ports[SipProfile.Standard], options.TextEncoding);
        await wire.WriteAsync(wire.Frame($"9300CNdemo{separator}COdemo{separator}CPWILLOW{separator}", 0) + "\n");
        StringAssert.StartsWith(await wire.ReadAsync(), "941AY0AZ");

        var longField = $"X9{new string('a', 255)}{separator}";
        var body = $"63001{Date}          AODEMO{separator}AA{PatronBarcode}{separator}AD1234{separator}" + string.Concat(Enumerable.Repeat(longField, 24));
        var packet = wire.Bytes(wire.Frame(body, 1));
        await wire.WriteAsync(packet.AsMemory(0, packet.Length - 1));
        await wire.WriteAsync(packet.AsMemory(packet.Length - 1));
        var response = await wire.ReadAsync();
        Assert.IsNotNull(response);
        StringAssert.Contains(response, $"AE{(encoding == "us-ascii" ? "Nora V?lin" : "Nora Vélin")}{separator}");
        Assert.AreEqual(wire.Frame(response[..^9], 1).TrimEnd('\r'), response);
    }

    [TestMethod]
    public async Task InvalidFramesDoNotApplyCheckoutOrAffectOtherClients()
    {
        await using var server = Start();
        using var wire = new WireClient(server.Ports[SipProfile.Standard]);
        await wire.WriteAsync(Login + "\r");
        Assert.AreEqual("941", await wire.ReadAsync());
        var checkout = $"11YN{Date}{new string(' ', 18)}AODEMO|AA{PatronBarcode}|AB{ItemBarcode}|AD1234|";
        foreach (var frame in new[] { "11\r", "11YN20260230" + checkout[12..] + "\r", checkout + "ABambiguous|\r",
            checkout + "CHno terminator\r", checkout + "CHx\0y|\r", checkout + "CH" + new string('x', 256) + "|\r" })
        {
            await wire.WriteAsync(frame);
            Assert.AreEqual("96", await wire.ReadAsync());
        }
        await wire.WriteAsync(new byte[] { (byte)'1', (byte)'1', 0xff, 0x0d });
        Assert.AreEqual("96", await wire.ReadAsync());

        // Reach the limit without a CR. This closes the offending connection only.
        await wire.WriteAsync(new string('a', 16 * 1024));
        Assert.IsNull(await wire.ReadAsync());

        using var healthy = Connect(server);
        Reply(healthy.Login("demo", "demo"), "941");
        Reply(healthy.ItemInformation(ItemBarcode), "1803");
        Reply(healthy.ItemCheckOut(PatronBarcode, "1234", ItemBarcode), "121N");
    }

    [TestMethod]
    public async Task InvalidVersionSignalsOfflineAndLoginAlgorithmsAreRejected()
    {
        await using var server = Start();
        using var client = Connect(server);
        StringAssert.Contains(Reply(client.AcsStatus("1", 80, "1.00"), "98NNNNNN"), "version 2.00");
        Reply(client.Login("demo", "demo", uidAlgorithm: "1"), "940");
        Reply(client.Login("demo", "demo"), "941");
        Reply(client.AcsStatus("2", 80, "2.00"), "98YYYYNY");
    }

    [TestMethod]
    [DataRow("--profile", "both", "--standard-port", "1", "--polaris-port", "1", "same listener port")]
    [DataRow("--profile", "nope", "--standard-port", "1", "--polaris-port", "2", "requires both")]
    [DataRow("--encoding", "not-an-encoding", "--standard-port", "1", "--polaris-port", "2", "Unknown text encoding")]
    [DataRow("--delimiter", ".", "--standard-port", "1", "--polaris-port", "2", "--delimiter requires")]
    [DataRow("--standard-port", "-1", "--log", "quiet", "--polaris-port", "2", "from 0 through 65535")]
    [DataRow("--standard-port", "65536", "--log", "quiet", "--polaris-port", "2", "from 0 through 65535")]
    [DataRow("--log", "chatty", "--standard-port", "1", "--polaris-port", "2", "requires quiet")]
    [DataRow("--fault", "random", "--standard-port", "1", "--polaris-port", "2", "requires none")]
    public void InvalidConfigIsRejected(string first, string firstValue, string second, string secondValue, string third, string thirdValue, string expected)
    {
        var error = Assert.ThrowsExactly<ArgumentException>(() => ServerOptions.Parse([first, firstValue, second, secondValue, third, thirdValue]));
        StringAssert.Contains(error.Message, expected);
    }

    [TestMethod]
    public void DefaultsAndSingleProfileOptionMatchTheDocumentedEndpoints()
    {
        var defaults = ServerOptions.Parse([]);
        Assert.AreEqual(6001, defaults.StandardPort);
        Assert.AreEqual(6002, defaults.PolarisPort);
        Assert.AreEqual('|', defaults.Delimiter);
        Assert.AreEqual("utf-8", defaults.TextEncoding.WebName);
        Assert.IsFalse(defaults.StrictAuth);
        var single = ServerOptions.Parse(["--profile", "polaris", "--polaris-port", "6302"]);
        Assert.IsNull(single.StandardPort);
        Assert.AreEqual(6302, single.PolarisPort);
        Assert.ThrowsExactly<ArgumentException>(() => ServerOptions.Parse(["--profile"]));
        Assert.ThrowsExactly<ArgumentException>(() => ServerOptions.Parse(["--unknown", "value"]));
    }

    [TestMethod]
    public void StrictAuthWorksBeforeBetweenAndAfterValueOptions()
    {
        var first = ServerOptions.Parse(["--strict-auth", "--profile", "polaris"]);
        Assert.IsTrue(first.StrictAuth);
        Assert.IsNull(first.StandardPort);
        Assert.AreEqual(6002, first.PolarisPort);

        var middle = ServerOptions.Parse(["--profile", "standard", "--strict-auth", "--standard-port", "6301"]);
        Assert.IsTrue(middle.StrictAuth);
        Assert.AreEqual(6301, middle.StandardPort);
        Assert.IsNull(middle.PolarisPort);
        Assert.IsTrue(ServerOptions.Parse(["--log", "quiet", "--strict-auth"]).StrictAuth);
        Assert.ThrowsExactly<ArgumentException>(() => ServerOptions.Parse(["--strict-auth", "--strict-auth"]));
        Assert.ThrowsExactly<ArgumentException>(() => ServerOptions.Parse(["--strict-auth", "true"]));
        Assert.ThrowsExactly<ArgumentException>(() => ServerOptions.Parse(["--profile", "--strict-auth"]));
        Assert.ThrowsExactly<ArgumentException>(() => ServerOptions.Parse(["--log", "quiet", "--strict-auth", "--log", "normal"]));
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(false, "Permissive authentication accepts arbitrary credentials for local simulation.")]
    [DataRow(true, "Strict authentication requires seeded credentials and records.")]
    public async Task StartupReportsTheSelectedAuthenticationMode(bool strict, string expected)
    {
        var command = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { typeof(SipMockServer).Assembly.Location, "--profile", "standard", "--standard-port", "0" })
        {
            command.ArgumentList.Add(arg);
        }
        if (strict)
        {
            command.ArgumentList.Add("--strict-auth");
        }

        using var process = Process.Start(command)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var listener = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (listener is null)
            {
                Assert.Fail(await process.StandardError.ReadToEndAsync(timeout.Token));
            }
            StringAssert.Matches(listener, new System.Text.RegularExpressions.Regex(@"^Standard SIP2 listening on 127\.0\.0\.1:[1-9][0-9]*$"));
            StringAssert.StartsWith(await process.StandardOutput.ReadLineAsync(timeout.Token), "Wire settings");
            Assert.AreEqual(expected, await process.StandardOutput.ReadLineAsync(timeout.Token));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
            await process.WaitForExitAsync(timeout.Token);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(false, true, nameof(SipProfile.Polaris))]
    [DataRow(true, false, nameof(SipProfile.Standard))]
    [DataRow(false, false, nameof(SipProfile.Standard))]
    [DataRow(true, true, nameof(SipProfile.Standard))]
    public async Task ListenersReportFixedPortsBeforeAutomaticPorts(bool standardFixed, bool polarisFixed, string firstProfile)
    {
        using var standardReservation = new TcpListener(IPAddress.Loopback, 0);
        using var polarisReservation = new TcpListener(IPAddress.Loopback, 0);
        standardReservation.Start();
        polarisReservation.Start();
        var standardPort = ((IPEndPoint)standardReservation.LocalEndpoint).Port;
        var polarisPort = ((IPEndPoint)polarisReservation.LocalEndpoint).Port;
        standardReservation.Stop();
        polarisReservation.Stop();

        await using var server = Start(new()
        {
            StandardPort = standardFixed ? standardPort : 0,
            PolarisPort = polarisFixed ? polarisPort : 0
        });
        Assert.AreEqual(firstProfile, server.Ports.Keys.First().ToString());
        var actualStandard = server.Ports[SipProfile.Standard];
        var actualPolaris = server.Ports[SipProfile.Polaris];
        Assert.IsTrue(actualStandard > 0 && actualPolaris > 0);
        Assert.AreNotEqual(actualStandard, actualPolaris);
        if (standardFixed)
        {
            Assert.AreEqual(standardPort, actualStandard);
        }
        if (polarisFixed)
        {
            Assert.AreEqual(polarisPort, actualPolaris);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task StartupFailureReleasesAlreadyBoundListenerAndCancellationClosesClients()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        occupied.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        var used = ((IPEndPoint)occupied.LocalEndpoint).Port;
        reservation.Stop();
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => Start(new() { StandardPort = port, PolarisPort = used }));
        StringAssert.Contains(error.Message, $"Could not bind Polaris on 127.0.0.1:{used}");
        reservation.Start();
        reservation.Stop();

        using var cancel = new CancellationTokenSource();
        await using var server = Start(new() { StandardPort = port, PolarisPort = 0 }, token: cancel.Token);
        using var first = new WireClient(server.Ports[SipProfile.Standard]);
        using var second = new WireClient(server.Ports[SipProfile.Polaris]);
        await first.WriteAsync(Status + "\r");
        await second.WriteAsync(Status + "\r");
        StringAssert.StartsWith(await first.ReadAsync(), "98");
        StringAssert.StartsWith(await second.ReadAsync(), "98");
        cancel.Cancel();
        await server.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(await first.ReadAsync());
        Assert.IsNull(await second.ReadAsync());
        reservation.Start();
    }
}
