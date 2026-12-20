using System.Text.Json;
using Clc.Sip.Helpers;

namespace Clc.Sip.Tests;

[TestClass]
public sealed class FieldDictionaryTests
{
    private sealed record DictionaryEntry(string Code, string Name, string Description, string[] Messages, Dictionary<string, string> Values);

    [TestMethod]
    public void ExampleMatchesCompiledNamesDescriptionsAndValueLabels()
    {
        using var sample = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "field-definitions.example.json")));
        var fields = sample.RootElement.GetProperty("fields").Deserialize<DictionaryEntry[]>(JsonSerializerOptions.Web);
        Assert.HasCount(96, fields);
        Assert.AreEqual(85, fields.Select(field => field.Code).Distinct().Count());
        Assert.AreEqual(55, fields.Sum(field => field.Values?.Count ?? 0));
        foreach (var field in fields)
        {
            foreach (var message in field.Messages ?? ["94"])
            {
                // Use a neutral login response for general entries and a complete header for each override.
                var header = message switch
                {
                    "10" => "101YNN20261022    083815",
                    "24" => "24              00120261022    083815",
                    "42" => "42Y",
                    "43" => "430120261022    08381520261022    083800004003",
                    "44" => "44Y",
                    "63" => "6300020261022    083815          ",
                    "64" => "64              00120261022    083815000100000000000600000000",
                    "93" => "9300",
                    "94" => "941",
                    _ => throw new AssertFailedException(message)
                };
                SipLogDetail Read(string value) => SipLogFields.DescribeMessage(header + field.Code + value + "|").Fields.Last();
                var detail = Read(field.Code == "BC" ? "19890101    000000" : "");
                var context = message + " " + field.Code;
                Assert.AreEqual(field.Code + " · " + field.Name, detail.Name, context);
                Assert.AreEqual(field.Description, detail.Description, context);
                foreach (var (value, meaning) in field.Values ?? [])
                {
                    Assert.AreEqual(meaning, Read(value).Meaning, context + " " + value);
                }
            }
        }
    }
}
