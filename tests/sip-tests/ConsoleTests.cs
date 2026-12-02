using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Clc.Sip.Tests.TestSupport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using sip_console;
using ConsoleProgram = sip_console.Program;

namespace Clc.Sip.Tests;

[TestClass]
[TestCategory("Regression")]
public sealed class ConsoleTests
{
    [TestMethod(DisplayName = "Console JSON and field aliases")]
    public void ConsoleJsonSupportsFieldAliases()
    {
        var input = """
            {"Host":"127.0.0.1","Port":5002,"Commands":[{"Sequence":1,"Name":"Login","Method":"93","FixedFields":"00","VariableFields":{"sipUsername":"test-user","sipPassword":"test-pass"}}]}
            """;
        var sequence = JsonConvert.DeserializeObject<SipConsoleCommandSequence>(input);
        Assert.AreEqual(1, sequence.Commands.Count);
        Assert.AreEqual("9300CNtest-user|COtest-pass|", sequence.Commands[0].ToCommandString());
        Assert.IsTrue(JObject.FromObject(sequence)["Sequence"] == null, "Sequence must be ignored by Newtonsoft.Json.");
    }

    [TestMethod(DisplayName = "Console PRTG output and escaping")]
    public void PrtgOutputEscapesCommandNames()
    {
        var command = new SipConsoleCommand { Name = "Status & <test>", SuccessRegex = "^98Y" };
        var xml = XDocument.Parse(ConsoleProgram.FormatResults(new[] { new SipResponse(command, "98Y", 0) }));
        Assert.AreEqual(command.Name, xml.Root.Element("result").Element("channel").Value);
        Assert.AreEqual("1", xml.Root.Element("result").Element("value").Value);
        Assert.AreEqual("prtg.standardlookups.boolean.statetrueok", xml.Root.Element("result").Element("valuelookup").Value);
    }

    [TestMethod(DisplayName = "Console usage")]
    public void ConsoleReportsUsageAndSupportsHelp()
    {
        var (exit, output) = RunConsole(Array.Empty<string>());
        Assert.AreEqual(2, exit);
        Assert.IsTrue(output.StartsWith("Usage:"), "Missing usage text.");
        Assert.AreEqual(0, RunConsole(new[] { "--help" }).ExitCode);
    }

    [TestMethod(DisplayName = "Console end to end")]
    [DataRow("98YAY0AZFDD1\r", true, "^98Y", "1", null)]
    [DataRow("98YAY0AZFDD1\r\n", false, @"\r\n\z", "1", null)]
    [DataRow("98YAY0AZFDD1\r\n", true, @"\r\n\z", "1", null)]
    [DataRow("98YAY0AZFDD1\r", true, @"\r\n\z", "0", "did not match")]
    [DataRow("98YAY0AZFDD1\r", true, "^98X", "0", "did not match")]
    [DataRow("98YAY0AZ0000\r", true, "^98Y", "0", "invalid or malformed")]
    [DataRow("98YAFSome status|\r", true, "^98Y", "0", "checksum is missing")]
    [DataRow("98YAY0AZXYZ1\r", true, "^98Y", "0", "invalid or malformed")]
    [DataRow("98YAY0AZFDD\r", true, "^98Y", "0", "invalid or malformed")]
    [DataRow("98YAY0AZ0000\r", false, "^98Y", "1", null)]
    [DataRow("98Y\r", false, "^98Y", "1", null)]
    public void ConsoleSubmitsCommandAndReportsPrtgResult(string response, bool checksum, string regex, string value, string diagnostic)
    {
        var root = ExchangeStatus(Encoding.ASCII.GetBytes(response), sequence =>
        {
            sequence.CheckChecksum = checksum;
            sequence.Commands[0].SuccessRegex = regex;
        });
        var result = root.Element("result");
        Assert.AreEqual("ACS & status", result.Element("channel").Value);
        Assert.AreEqual(value, result.Element("value").Value);
        if (diagnostic == null)
        {
            Assert.IsNull(root.Element("text"));
        }
        else
        {
            StringAssert.Contains(root.Element("text")?.Value, diagnostic);
        }
    }

    [TestMethod]
    [DataRow("ED40", "FBA1", "1")]
    [DataRow("FA5C", "FB78", "1")]
    [DataRow("ED40", "0000", "0")]
    public void ConsoleValidatesShiftJisChecksumsOnReceivedBytes(string fieldBytes, string checksum, string value)
    {
        // These two Windows-932 byte pairs decode to the same field character.
        byte[] response = [.."98YAF"u8, ..Convert.FromHexString(fieldBytes), ..Encoding.ASCII.GetBytes($"|AY0AZ{checksum}\r")];
        var root = ExchangeStatus(response, sequence => sequence.EncodingName = "shift_jis");

        Assert.AreEqual(value, root.Element("result").Element("value").Value);
    }

    [TestMethod]
    public void PrtgBoundsTheFailureSummaryAndRetainsEveryChannel()
    {
        var responses = Enumerable.Range(1, 32).Select(i =>
            new SipResponse(new SipConsoleCommand { Name = $"Station {i:00} circulation status", SuccessRegex = "^98N" }, "98Y", 0));

        var root = XDocument.Parse(ConsoleProgram.FormatResults(responses)).Root;
        var values = root.Elements("result").Select(result => result.Element("value").Value).ToArray();
        Assert.HasCount(32, values);
        Assert.IsTrue(values.All(value => value == "0"));
        var summary = root.Element("text").Value;
        Assert.AreEqual(2000, summary.Length);
        StringAssert.StartsWith(summary, "Station 01 circulation status failed.");
        StringAssert.EndsWith(summary, "...");
    }

    [TestMethod]
    public void PrtgShowsTheFailureReasonForANumberedChannel()
    {
        var command = new SipConsoleCommand { Name = "Branch #2 status", SuccessRegex = "^98N" };

        var root = XDocument.Parse(ConsoleProgram.FormatResults([new SipResponse(command, "98Y", 0)])).Root;

        Assert.AreEqual(command.Name, root.Element("result").Element("channel").Value);
        Assert.AreEqual("0", root.Element("result").Element("value").Value);
        Assert.AreEqual("Branch No. 2 status failed. The response did not match the success expression.", root.Element("text").Value);
    }

    [TestMethod]
    public void PrtgSummaryTruncationDoesNotSplitAnEmoji()
    {
        var name = new string('x', 1996) + "\U0001F642";
        var command = new SipConsoleCommand { Name = name, SuccessRegex = "^98N" };

        var root = XDocument.Parse(ConsoleProgram.FormatResults([new SipResponse(command, "98Y", 0)])).Root;

        Assert.AreEqual(name, root.Element("result").Element("channel").Value);
        Assert.AreEqual(new string('x', 1996) + "...", root.Element("text").Value);
    }

    [TestMethod]
    [DataRow(false, "timed out")]
    [DataRow(true, "before sending a complete response")]
    public void TransportFailuresProducePrtgErrorsWithoutSuccessfulChannels(bool closeEarly, string diagnostic)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            _ = SipRequest.ReadFrom(peer);
            var stream = peer.GetStream();
            if (closeEarly)
            {
                await stream.WriteAsync("98YAY0AZFDD1"u8.ToArray(), deadline.Token);
            }
            else
            {
                Assert.AreEqual(0, await stream.ReadAsync(new byte[1], deadline.Token));
            }
        });
        var sequence = StatusSequence(listener);
        sequence.CheckChecksum = false;
        sequence.TransactionTimeoutSeconds = 1;

        var (exit, output) = RunConsole(new[] { JsonConvert.SerializeObject(sequence) });

        Assert.AreEqual(1, exit);
        var root = XDocument.Parse(output).Root;
        Assert.AreEqual("1", root.Element("error")?.Value);
        Assert.IsNull(root.Element("result"));
        StringAssert.Contains(root.Element("text")?.Value, diagnostic);
        server.WaitAsync(deadline.Token).GetAwaiter().GetResult();
    }

    private static XElement ExchangeStatus(byte[] response, Action<SipConsoleCommandSequence> configure)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            var request = SipRequest.ReadFrom(peer);
            await peer.GetStream().WriteAsync(response, deadline.Token);
            return request;
        });
        var sequence = StatusSequence(listener);
        configure(sequence);
        var (exit, output) = RunConsole([JsonConvert.SerializeObject(sequence)]);

        Assert.AreEqual(0, exit);
        StringAssert.StartsWith(server.WaitAsync(deadline.Token).GetAwaiter().GetResult(), "9901002.00|AY0AZ");
        return XDocument.Parse(output).Root;
    }

    private static SipConsoleCommandSequence StatusSequence(TcpListener listener)
    {
        var sequence = new SipConsoleCommandSequence("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        sequence.AddCommand(new SipConsoleCommand { Name = "ACS & status", Method = "99", FixedFields = "01002.00", SuccessRegex = "^98Y" });
        return sequence;
    }

    private static (int ExitCode, string Output) RunConsole(string[] args)
    {
        var previous = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            return (ConsoleProgram.Main(args), output.ToString());
        }
        finally { Console.SetOut(previous); }
    }
}
