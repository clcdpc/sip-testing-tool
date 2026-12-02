using System.Globalization;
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
    [DataRow("|")]
    [DataRow("")]
    [DataRow(null)]
    [DataRow(".")]
    [DataRow("9")]
    public void ConsoleSubmitsCommandAndReportsPrtgResult(string delimiter)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(() =>
        {
            using var peer = listener.AcceptTcpClient();
            var request = SipRequest.ReadFrom(peer);
            peer.GetStream().Write(Encoding.ASCII.GetBytes("98YAY0AZFDD1\r"));
            return request;
        });
        var example = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "acs-status.json"));
        var sequence = JsonConvert.DeserializeObject<SipConsoleCommandSequence>(example);
        sequence.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        sequence.Commands.Single().FieldTerminator = delimiter;
        var (exit, output) = RunConsole(new[] { JsonConvert.SerializeObject(sequence) });
        Assert.AreEqual(0, exit, output);
        var result = XDocument.Parse(output).Root.Element("result");
        Assert.AreEqual("ACS Status", result.Element("channel").Value);
        Assert.AreEqual("1", result.Element("value").Value);
        Assert.AreEqual("9901002.00AY0AZFCA8\r", server.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult());
    }

    [TestMethod]
    [DataRow(";", "café\t kiosk!? |", null, "9300CNcafé\t kiosk!? |;AY0AZF727\r")]
    [DataRow("|", "user", "pass", "9300CNuser|COpass|AY0AZF83E\r")]
    [DataRow("0", "user", "pass", "9300CNuser0COpass0AY0AZF8D6\r")]
    public void ConsoleWritesExactWireFormatWithTaggedFields(string delimiter, string username, string password, string expected)
    {
        using var server = new CommandProbe();
        var sequence = new SipConsoleCommandSequence("127.0.0.1", server.Port);
        var command = new SipConsoleCommand { Method = "93", FixedFields = "00", FieldTerminator = delimiter, SuccessRegex = "^98" };
        command.VariableFields.Add("SIPUsername", username);
        if (password != null)
        {
            command.VariableFields.Add("sipPassword", password);
        }

        sequence.AddCommand(command);
        sequence.Run();

        CollectionAssert.AreEqual(new[] { expected }, server.Messages);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(null)]
    public void ConsoleRequiresADelimiterForTaggedFields(string delimiter)
    {
        var command = new SipConsoleCommand { Method = "93", FixedFields = "00", FieldTerminator = delimiter };
        command.VariableFields.Add("sipUsername", "user");

        var error = Assert.Throws<ArgumentException>(() => command.ToCommandString());

        StringAssert.Contains(error.Message, nameof(SipConsoleCommand.FieldTerminator));
    }

    [TestMethod]
    [DataRow("user|name", "|", "UTF-8")]
    [DataRow("user;name", ";", "UTF-8")]
    [DataRow("user0name", "0", "UTF-8")]
    [DataRow("user\rname", "|", "UTF-8")]
    [DataRow("user\nname", "|", "UTF-8")]
    [DataRow("user\0name", "|", "UTF-8")]
    [DataRow("user\uFF5Cname", "|", "windows-1252")]
    public async Task ConsoleRejectsReservedCharactersBeforeWriting(string value, string delimiter, string encoding)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(() =>
        {
            using var peer = listener.AcceptTcpClient();
            return SipRequest.ReadFrom(peer);
        });
        var sequence = new SipConsoleCommandSequence("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port) { EncodingName = encoding };
        var command = new SipConsoleCommand { Method = "93", FixedFields = "00", FieldTerminator = delimiter };
        command.VariableFields.Add("sipUsername", value);
        sequence.AddCommand(command);

        var (exit, output) = RunConsole(new[] { JsonConvert.SerializeObject(sequence) });

        Assert.AreEqual(1, exit);
        StringAssert.Contains(XDocument.Parse(output).Root.Element("text").Value, "SIP CN");
        Assert.AreEqual("", await server.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    [DataRow("9|9", "01002.00", "Method", "|")]
    [DataRow("99 ", "01002.00", "Method", "|")]
    [DataRow("99", "01002.00\r", "FixedFields", "|")]
    [DataRow("99", "01002.00\r", "FixedFields", "")]
    [DataRow("99", "0100\r.00", "FixedFields", ".")]
    [DataRow("99", "01002.000", "FixedFields", ".")]
    [DataRow("91", "test.value", "FixedFields", ".")]
    public void ConsoleIdentifiesAnInvalidHeader(string method, string fixedFields, string field, string delimiter)
    {
        var command = new SipConsoleCommand { Method = method, FixedFields = fixedFields, FieldTerminator = delimiter };
        var error = Assert.Throws<ArgumentException>(() => command.ToCommandString());
        StringAssert.Contains(error.Message, field);
    }

    [TestMethod]
    public void ConsoleUsesInvariantAmountsAndNowPlaceholders()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
            var command = new SipConsoleCommand { Method = "37", FixedFields = "{now}0102USD" };
            command.VariableFields.Add("BV", "12.300");
            var before = DateTime.Now.ToString("yyyyMMdd    HHmmss", CultureInfo.InvariantCulture);
            var body = command.ToCommandString();
            var after = DateTime.Now.ToString("yyyyMMdd    HHmmss", CultureInfo.InvariantCulture);

            Assert.AreEqual("37", body[..2]);
            Assert.IsTrue(string.CompareOrdinal(before, body[2..20]) <= 0 && string.CompareOrdinal(body[2..20], after) <= 0);
            Assert.AreEqual("0102USDBV12.300|", body[20..]);

            command.VariableFields["BV"] = "12,30";
            StringAssert.Contains(Assert.Throws<ArgumentException>(() => command.ToCommandString()).Message, "BV");
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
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
