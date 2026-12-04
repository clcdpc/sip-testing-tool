using System.Xml.Linq;
using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class RunnerTests
{
    [TestMethod]
    [DoNotParallelize]
    public async Task ConsoleRunnerConnectsAndExecutesASequenceWithAMatchingEncodingAndDelimiter()
    {
        var options = ServerOptions.Parse(["--profile", "standard", "--delimiter", "^", "--encoding", "iso-8859-1"]) with { StandardPort = 0 };
        await using var server = Start(options);
        var input = $$"""
            {"Host":"127.0.0.1", "Port":{{server.Ports[SipProfile.Standard]}}, "EncodingName":"iso-8859-1", "TransactionTimeoutSeconds":5,
             "Commands":[
                {"Sequence":1,"Name":"Login","Method":"93","FixedFields":"00","FieldTerminator":"^","VariableFields":{"CN":"demo","CO":"demo"},"SuccessRegex":"^941"},
                {"Sequence":2,"Name":"ACS status","Method":"99","FixedFields":"01002.00","SuccessRegex":"BXYYYNYYYYYYYNNNYY"},
                {"Sequence":3,"Name":"Patron","Method":"23","FixedFields":"001{now}","FieldTerminator":"^","VariableFields":{"AO":"DEMO","AA":"{{PatronBarcode}}","AD":"1234"},"SuccessRegex":"AENora Vélin\\^"}
             ]}
            """;
        using var output = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(output);
            Assert.AreEqual(0, sip_console.Program.Main([input]), output.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
        var root = XElement.Parse(output.ToString());
        CollectionAssert.AreEqual(new[] { "1", "1", "1" }, root.Elements("result").Select(element => element.Element("value")?.Value).ToArray(), output.ToString());
    }

    [TestMethod]
    public async Task ChecksumFaultOccursAfterCheckoutAndAResendReturnsTheUncorruptedReply()
    {
        await using var server = Start(new() { StandardPort = 0, PolarisPort = null, Fault = Fault.BadChecksum });
        using var client = Connect(server);
        Reply(client.Login("demo", "demo"), "941");
        var damaged = client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode);
        Assert.AreEqual(SipChecksumStatus.Invalid, damaged.ChecksumStatus);
        Assert.IsFalse(damaged.ConnectionReset);
        Reply(client.ItemInformation(ItemBarcode), "1804");

        using var wire = new WireClient(server.Ports[SipProfile.Standard]);
        await wire.WriteAsync(wire.Frame(Login, 0));
        StringAssert.StartsWith(await wire.ReadAsync(), "941");
        await wire.WriteAsync(wire.Frame($"11YN{Date}{new string(' ', 18)}AODEMO|AA{PatronBarcode}|AB20000000000011|AD1234|", 1));
        var invalid = await wire.ReadAsync();
        Assert.IsNotNull(invalid);
        Assert.AreNotEqual(wire.Frame(invalid[..^9], 1).TrimEnd('\r'), invalid);
        await wire.WriteAsync("97AZFEF5\r");
        Assert.AreEqual(wire.Frame(invalid[..^9], 1).TrimEnd('\r'), await wire.ReadAsync());
    }

    [TestMethod]
    public async Task DisconnectFaultLeavesTheCommittedLoanVisibleFromAnotherConnection()
    {
        await using var server = Start(new() { StandardPort = null, PolarisPort = 0, Fault = Fault.Disconnect });
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Login("demo", "demo"), "941");
        Assert.IsTrue(client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode).ConnectionReset);
        using var observer = Connect(server, SipProfile.Polaris);
        Reply(observer.Login("demo", "demo"), "941");
        Reply(observer.ItemInformation(ItemBarcode), "1804");
    }
}
