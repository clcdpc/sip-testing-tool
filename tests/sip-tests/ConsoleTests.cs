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
    [DataRow("98YAY0AZFDD1\r", true, "^98X", "0", "did not match")]
    [DataRow("98YAY0AZ0000\r", true, "^98Y", "0", "invalid or malformed")]
    [DataRow("98YAFSome status|\r", true, "^98Y", "0", "checksum is missing")]
    [DataRow("98YAY0AZXYZ1\r", true, "^98Y", "0", "invalid or malformed")]
    [DataRow("98YAY0AZFDD\r", true, "^98Y", "0", "invalid or malformed")]
    [DataRow("98YAY0AZ0000\r", false, "^98Y", "1", null)]
    [DataRow("98Y\r", false, "^98Y", "1", null)]
    public void ConsoleSubmitsCommandAndReportsPrtgResult(string response, bool checksum, string regex, string value, string diagnostic)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(() =>
        {
            using var peer = listener.AcceptTcpClient();
            var request = SipRequest.ReadFrom(peer);
            peer.GetStream().Write(Encoding.ASCII.GetBytes(response));
            return request;
        });
        var sequence = StatusSequence(listener);
        sequence.CheckChecksum = checksum;
        sequence.Commands[0].SuccessRegex = regex;
        var (exit, output) = RunConsole(new[] { JsonConvert.SerializeObject(sequence) });
        Assert.AreEqual(0, exit);
        var root = XDocument.Parse(output).Root;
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
        Assert.IsTrue(server.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult().StartsWith("9901002.00|AY0AZ"), "Unexpected console request.");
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
