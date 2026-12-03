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
        Assert.IsNull(JObject.FromObject(sequence)["Sequence"]);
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

    [TestMethod]
    [DataRow("[{\"sipPassword\":\"secret\"}]", "Invalid command sequence JSON")]
    [DataRow("\uFEFF  [{\"sipPassword\":\"secret\"}]", "Invalid command sequence JSON")]
    [DataRow("unreadable-secret/commands.json", "read the command sequence file")]
    public void InputErrorsDoNotEchoTheArgument(string argument, string diagnostic)
    {
        var (exit, output) = RunConsole([argument]);
        Assert.AreEqual(1, exit);
        var root = XDocument.Parse(output).Root;
        Assert.AreEqual("1", root.Element("error")?.Value);
        StringAssert.Contains(root.Element("text")?.Value, diagnostic);
        Assert.IsFalse(output.Contains("secret"));
    }

    [TestMethod]
    [DataRow("20240229   Q2359590102USD")]
    [DataRow("20240229    2359599900EUR")]
    public void BomPrefixedFeeScriptSendsItsHeaderAndVendorField(string header)
    {
        using var server = new CommandProbe();
        var sequence = new SipConsoleCommandSequence("127.0.0.1", server.Port);
        sequence.AddCommand(new SipConsoleCommand { Name = "Payment", Method = "37", FixedFields = header,
            VariableFields = new() { ["BV"] = "1.25", ["AO"] = "branch", ["patronBarcode"] = "test", ["U4"] = "sample" } });

        var (exit, output) = RunConsole(["\uFEFF  " + JsonConvert.SerializeObject(sequence)]);

        Assert.AreEqual(0, exit, output);
        Assert.AreEqual("1", XDocument.Parse(output).Root.Element("result")?.Element("value")?.Value);
        StringAssert.StartsWith(server.Messages.Single(), $"37{header}BV1.25|AObranch|AAtest|U4sample|AY0AZ");
    }

    [TestMethod(DisplayName = "Bundled ACS Status end to end")]
    [DataRow("|")]
    [DataRow("")]
    [DataRow(null)]
    [DataRow(".")]
    [DataRow("9")]
    public void ConsoleSendsBundledAcsStatusWithFixedFieldsOnly(string delimiter)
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
        var command = new SipConsoleCommand { Name = "Login", Method = "93", FixedFields = "00", FieldTerminator = delimiter, SuccessRegex = "^98" };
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
    public void ConsoleRejectsReservedCharactersBeforeConnecting(string value, string delimiter, string encoding)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var sequence = new SipConsoleCommandSequence("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port) { EncodingName = encoding };
        var command = new SipConsoleCommand { Name = "Login", Method = "93", FixedFields = "00", FieldTerminator = delimiter };
        command.VariableFields.Add("sipUsername", value);
        sequence.AddCommand(command);

        var (exit, output) = RunConsole(new[] { JsonConvert.SerializeObject(sequence) });

        Assert.AreEqual(1, exit);
        StringAssert.Contains(XDocument.Parse(output).Root.Element("text").Value, "SIP CN");
        Assert.IsFalse(listener.Pending(), "An invalid field must prevent even a TCP connection.");
    }

    [TestMethod]
    [DataRow("EncodingName", "unknown-charset", "EncodingName")]
    [DataRow("TransactionTimeoutSeconds", "301", "TransactionTimeoutSeconds")]
    [DataRow("Port", "0", "port")]
    [DataRow("Host", " ", "Host")]
    [DataRow("Commands", "null", "Commands")]
    [DataRow("Commands", "[]", "Commands")]
    [DataRow("Commands", "{}", "Commands")]
    [DataRow("Commands[1]", "null", "Command 2")]
    [DataRow("Commands[0].SuccessRegex", "([secret", "Command 1: SuccessRegex")]
    [DataRow("Commands[1].SuccessRegex", "([secret", "Command 2: SuccessRegex")]
    [DataRow("Commands[1].Method", "ab", "Command 2: Method")]
    [DataRow("Commands[1].FixedFields", "{now}|secret", "Command 2: SIP FixedFields")]
    [DataRow("Commands[1].Name", "secret\0", "Command 2: Name")]
    [DataRow("Commands[1]", """{"Method":"99"}""", "Command 2: Name")]
    [DataRow("Commands[1].Name", null, "Command 2: Name")]
    [DataRow("Commands[1].Name", "  ", "Command 2: Name")]
    [DataRow("Commands[1].Name", "ACS & status", "Command 2: Name")]
    [DataRow("Commands[1].Name", " acs & STATUS ", "Command 2: Name")]
    [DataRow("Commands[1].VariableFields", "{}", "BV", "37")]
    [DataRow("Commands[1].FixedFields", null, "Command 2: Fee Paid FixedFields", "37")]
    [DataRow("Commands[1].FixedFields", "{now}01", "Command 2: Fee Paid FixedFields", "37")]
    [DataRow("Commands[1].FixedFields", "20250229    1200000102USD", "Command 2: Fee Paid FixedFields", "37")]
    [DataRow("Commands[1].FixedFields", "20240229  QQ1200000102USD", "Command 2: Fee Paid FixedFields", "37")]
    [DataRow("Commands[1].FixedFields", "{now}Q102USD", "Command 2: Fee Paid FixedFields", "37")]
    [DataRow("Commands[1].FixedFields", "{now}01Q2USD", "Command 2: Fee Paid FixedFields", "37")]
    [DataRow("Commands[1].FixedFields", "{now}0102US1", "Command 2: Fee Paid FixedFields", "37")]
    [DataRow("Commands[1].FieldTerminator", "||", "Command 2: FieldTerminator")]
    [DataRow("Commands[1].FieldTerminator", "9", "Command 2: SIP AD")]
    [DataRow("Commands[1].Sequence", "secret", "Commands[1].Sequence")]
    [DataRow("Commands[1].VariableFields", """{"BV":"secret{now}"}""", "BV", "37")]
    [DataRow("Commands[1].VariableFields", """{"sipPassword":"secret|"}""", "Command 2: SIP CO")]
    [DataRow("Commands[1].VariableFields", """{"sipPassword":"secret🙂"}""", "Command 2: SIP CO")]
    [DataRow("Commands[1].VariableFields", """{"itemBarcod":"secret"}""", "itemBarcod")]
    [DataRow("Commands[1].VariableFields", """{"$id":"secret","U4":"sample"}""", """Command 2: Invalid variable field identifier "$id".""")]
    [DataRow("Commands[1].VariableFields", """{"$ref":"secret"}""", """Command 2: Invalid variable field identifier "$ref".""")]
    [DataRow("Commands[1].VariableFields", """{"aB":"secret"}""", "aB")]
    [DataRow("Commands[1].VariableFields", """{"A":"secret"}""", "identifier")]
    [DataRow("Commands[1].VariableFields", """{"4A":"secret"}""", "identifier")]
    [DataRow("Commands[1].VariableFields", """{"A!":"secret"}""", "identifier")]
    [DataRow("Commands[1].VariableFields", """{"A\u0001":"secret"}""", "identifier")]
    public void InvalidScriptProducesOnlyAnErrorBeforeConnecting(string path, string input, string diagnostic, string method = "93")
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var sequence = StatusSequence(listener);
        sequence.TransactionTimeoutSeconds = 1;
        sequence.EncodingName = "us-ascii";
        sequence.AddCommand(new SipConsoleCommand { Method = method, Name = "Second", SuccessRegex = "^98",
            FixedFields = method == "37" ? "{now}0102USD" : null,
            VariableFields = new() { ["patronPin"] = "{now}", ["BV"] = "1.25" } });
        var json = JObject.FromObject(sequence);
        var token = json.SelectToken(path);
        var jsonValue = path is "Commands" or "Commands[1]" or "Commands[1].VariableFields";
        token.Replace(jsonValue ? JToken.Parse(input) : new JValue(input));

        var (exit, output) = RunConsole([json.ToString()]);

        Assert.AreEqual(1, exit);
        var root = XDocument.Parse(output).Root;
        Assert.AreEqual("1", root.Element("error")?.Value);
        Assert.IsNull(root.Element("result"));
        StringAssert.Contains(root.Element("text")?.Value, diagnostic);
        Assert.IsFalse(output.Contains("secret"));
        Assert.IsFalse(listener.Pending(), "No TCP connection or request should reach the listener.");
    }

    [TestMethod]
    public void EachCommandUsesItsOwnSendTimeInSequenceOrder()
    {
        using var server = new CommandProbe();
        var sequence = new SipConsoleCommandSequence("127.0.0.1", server.Port);
        var later = new SipConsoleCommand { Name = "later", Sequence = 2, Method = "81",
            VariableFields = new() { ["U4"] = "{now}", ["AB"] = "{now}" } };
        sequence.AddCommand(later);
        sequence.AddCommand(new SipConsoleCommand { Name = "first", Sequence = 1, Method = "80",
            FixedFields = "{now}", VariableFields = new() { ["ITEMbarcode"] = "{now}" } });
        var clockReads = 0;
        DateTime LocalNow()
        {
            Assert.AreEqual(clockReads, server.Messages.Length, "Clock must be read just before each send.");
            return new DateTime(2026, 12, 2, 10, 20, 30).AddMinutes(clockReads++);
        }

        var responses = sequence.Run(LocalNow);

        Assert.AreEqual(2, clockReads);
        CollectionAssert.AreEqual(new[] { "first", "later" }, responses.Select(r => r.Command.Name).ToArray());
        StringAssert.StartsWith(server.Messages[0], "8020261202    102030AB20261202    102030|AY0AZ");
        StringAssert.StartsWith(server.Messages[1], "81U420261202    102130|AB20261202    102130|AY1AZ");
    }

    [TestMethod]
    public void TimestampExpansionRespectsFieldBoundaries()
    {
        var command = new SipConsoleCommand { Method = "35", FieldTerminator = "0", FixedFields = "{now}" };
        var date = new DateTime(2026, 12, 2, 10, 20, 30);
        Assert.AreEqual("3520261202    102030", SipConsoleCommand.Expand(command.PrepareBody(Encoding.UTF8), date));

        command.FieldTerminator = "}";
        command.VariableFields["U4"] = "{now";
        Assert.AreEqual("3520261202    102030U4{now}", SipConsoleCommand.Expand(command.PrepareBody(Encoding.UTF8), date));
    }

    [TestMethod]
    public void MatchDeadlineFailsOnlyItsChannel()
    {
        using var server = new CommandProbe("98" + string.Concat(Enumerable.Repeat("ab", 30000)) + "\r");
        var sequence = new SipConsoleCommandSequence("127.0.0.1", server.Port) { CheckChecksum = false };
        // Repeated zero-width checks have a fixed work bound, even without a deadline.
        const string expensive = "^98(?:(?=(?:ab){16000})ab){12000}";
        sequence.AddCommand(new SipConsoleCommand { Name = "Slow", Method = "99", SuccessRegex = expensive });
        sequence.AddCommand(new SipConsoleCommand { Name = "Status", Method = "99", SuccessRegex = "^98" });

        var (exit, output) = RunConsole([JsonConvert.SerializeObject(sequence)]);

        Assert.AreEqual(0, exit, output);
        var root = XDocument.Parse(output).Root;
        CollectionAssert.AreEqual(new[] { "0", "1" }, root.Elements("result").Select(r => r.Element("value").Value).ToArray());
        Assert.AreEqual("Slow failed. Response matching exceeded its deadline.", root.Element("text").Value);
    }

    [TestMethod]
    public void RepeatedAccessRetainsTheEvaluatedOutcome()
    {
        var command = new SipConsoleCommand { Name = "Status", SuccessRegex = "^98" };
        var result = new SipResponse { Command = command, Received = "98Y" };
        Assert.IsTrue(result.IsSuccess);
        command.SuccessRegex = "[";
        Assert.IsNull(result.FailureReason);
        Assert.AreEqual("Status - True - 98Y", result.ToString());
        Assert.AreEqual("1", XDocument.Parse(ConsoleProgram.FormatResults([result])).Root.Element("result").Element("value").Value);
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
    [DataRow("98Y\r", false, null, "1", null)]
    [DataRow("98Y\r", false, "  ", "1", null)]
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

        Assert.AreEqual(0, exit, output);
        Assert.AreEqual("9901002.00AY0AZFCA8\r", server.WaitAsync(deadline.Token).GetAwaiter().GetResult());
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
