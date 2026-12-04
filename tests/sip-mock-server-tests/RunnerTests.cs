using System.Xml.Linq;
using sip_console;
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
    public async Task ConsoleExplicitlyResendsAfterCheckoutChecksumFaultAndContinuesInSequence()
    {
        await using var server = Start(new() { StandardPort = 0, PolarisPort = null, Fault = Fault.BadChecksum });
        const string borrower = "10000000000002";
        const string rental = "20000000000006";
        var sequence = new SipConsoleCommandSequence("127.0.0.1", server.Ports[SipProfile.Standard]) { TransactionTimeoutSeconds = 5 };
        sequence.Commands.AddRange([
            new() { Name = "Login", Method = "93", FixedFields = "00", SuccessRegex = "^941",
                VariableFields = new() { ["CN"] = "demo", ["CO"] = "demo", ["CP"] = "WILLOW" } },
            new() { Name = "Checkout", Method = "11", FixedFields = "YN{now}" + new string(' ', 18), SuccessRegex = "^121",
                VariableFields = new() { ["AO"] = "DEMO", ["AA"] = borrower, ["AD"] = "2345", ["AB"] = rental, ["BO"] = "Y" } },
            new() { Name = "Resend", Method = "97", SuccessRegex = "^121" },
            new() { Name = "Item Information", Method = "17", FixedFields = "{now}", SuccessRegex = "^1804",
                VariableFields = new() { ["AO"] = "DEMO", ["AB"] = rental } }
        ]);

        var results = sequence.Run();
        var checkout = results[1];
        var resent = results[2];
        Assert.AreEqual(SipChecksumStatus.Invalid, checkout.ChecksumStatus);
        Assert.AreEqual(SipChecksumStatus.Valid, resent.ChecksumStatus);
        Assert.AreEqual(checkout.Received.TrimEnd('\r')[..^4], resent.Received.TrimEnd('\r')[..^4]);
        StringAssert.Contains(resent.Received, "AY1AZ");
        Assert.AreEqual(SipChecksumStatus.Valid, results[3].ChecksumStatus);
        StringAssert.Contains(results[3].Received, "AY2AZ");

        var monitor = XElement.Parse(sip_console.Program.FormatResults(results));
        CollectionAssert.AreEqual(new[] { "1", "0", "1", "1" }, monitor.Elements("result").Select(result => result.Element("value")?.Value).ToArray());
        Assert.AreEqual("Checkout failed. The response checksum is invalid or malformed.", monitor.Element("text")?.Value);

        using var observer = Connect(server);
        Reply(observer.Login("demo", "demo"), "941");
        var account = Reply(observer.PatronInformation(borrower, "2345", "charged"), "64");
        Assert.AreEqual(rental, Field(account, "AU"));
        Assert.AreEqual("2.50", Field(account, "BV"));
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
