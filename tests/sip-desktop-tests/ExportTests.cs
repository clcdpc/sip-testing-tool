using System.Globalization;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.Tests.TestSupport;
using Clc.Sip.Helpers;

namespace Clc.Sip.Desktop.Tests;

[TestClass]
[TestCategory("Avalonia")]
public sealed class ExportTests
{
    [TestMethod]
    [DataRow("9300CNoperator|COlogin-secret|CPdesk|AY3AZ1234", "9300CNoperator|CO[redacted]|CPdesk|AY3AZ[omitted]")]
    [DataRow("941COechoed-secret|CQY|AFcafé|", "941CO[redacted]|CQY|AFcafé|")]
    [DataRow("35" + "20261202    100000" + "AOmain|AAcard|ACterminal-secret|ADpatron-pin|", "35" + "20261202    100000" + "AOmain|AAcard|AC[redacted]|AD[redacted]|")]
    [DataRow("941U4diagnostic|CQY|AY0AZAB12", "941U4diagnostic|CQY|AY0AZAB12")]
    [DataRow("941AEReader|CQY|", "941AE[omitted: ambiguous field]|CQY|")]
    [DataRow("9300CNoperator|coend-secret", "9300CNoperator|co[redacted]")]
    [DataRow("9300CNoperatorCOjoined-secret|CPdesk|", "9300CN[omitted: ambiguous field]|CPdesk|")]
    [DataRow("93COheader-secret|", "[message omitted: unrecognized SIP structure]")]
    [DataRow("93cOAFheader-secret|", "[message omitted: unrecognized SIP structure]")]
    [DataRow("930aDFheader-secret|", "[message omitted: unrecognized SIP structure]")]
    [DataRow("9300CNoperator^COcustom-secret^", "[message omitted: unrecognized SIP structure]")]
    [DataRow("4500ACunknown-secret|", "[message omitted: unrecognized SIP structure]")]
    [DataRow("941AFbefore|?ACbroken-secret|", "[message omitted: unrecognized SIP structure]")]
    public void RedactionParsesBothDirectionsAndOmitsAmbiguousData(string message, string expected)
        => Assert.AreEqual(expected, SipLogFields.RedactCredentials(message));

    [TestMethod]
    [DataRow("2300020261202    100000AOmain|AAC123|")]
    [DataRow("24" + "              " + "00020261202    100000AOmain|AAD123|AEJones|BLY|CQY|")]
    public void RedactionPreservesPatronBarcodesAcrossFieldBoundaries(string message)
        => Assert.AreEqual(message, SipLogFields.RedactCredentials(message));

    [TestMethod]
    [DataRow("ac")]
    [DataRow("Ad")]
    [DataRow("cO")]
    public void RedactionUsesTheSameCredentialTagsAtBoundariesAndInsideValues(string tag)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var message = $"941{tag}first-secret|AFhello{tag}second-secret|CQY|AY0AZABCD";
            Assert.AreEqual($"941{tag}[redacted]|AF[omitted: ambiguous field]|CQY|AY0AZ[omitted]",
                SipLogFields.RedactCredentials(message));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WriterFailurePreservesExistingExportAndCleansUp(bool settings)
    {
        using var scratch = new ScratchDirectory();
        var path = Path.Combine(scratch.Path, settings ? "settings.sipc" : "messages.txt");
        await File.WriteAllTextAsync(path, "original");

        var error = await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(path, async stream =>
        {
            if (settings) { await SettingsStore.ExportAsync(stream, SessionTestData.SampleFields()); }
            else { await TranscriptExport.WriteAsync(stream, "--> 941"); }
            Assert.IsTrue(stream.Position > 0);
            throw new IOException("injected write failure");
        }));
        Assert.AreEqual("injected write failure", error.Message);
        Assert.AreEqual("original", await File.ReadAllTextAsync(path));
        CollectionAssert.AreEqual(new[] { path }, Directory.GetFileSystemEntries(scratch.Path));
    }
}
