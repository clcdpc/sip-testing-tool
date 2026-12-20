using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class IdentifierTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task InstitutionAndBranchMatchingRespectAuthenticationMode(bool polaris, bool strict)
    {
        await using var server = Start(EphemeralPorts with { StrictAuth = strict });
        using var client = Connect(server, polaris ? SipProfile.Polaris : SipProfile.Standard);
        foreach (var cp in new[] { "", "CP|", "CPMAIN|", "CPmain|", "CPMain|", "CPWILLOW|", "CPwillow|", "CPWillow|", "CPUNKNOWN|" })
        {
            var accepted = cp != "CPUNKNOWN|" && (!strict || cp == cp.ToUpperInvariant());
            Reply(client.Custom($"9300CNdemo|COdemo|{cp}"), accepted ? "941" : "940");
            if (accepted)
            {
                var expected = cp.Equals("CPWILLOW|", StringComparison.OrdinalIgnoreCase) ? "WILLOW" : "MAIN";
                Assert.AreEqual(expected, Field(Reply(client.AcsStatus(), "98"), "AN"));
            }
        }
        Reply(client.Login("demo", "demo", "authenticate"), "940");
        Reply(client.Login("demo", "demo", "AUTHENTICATE"), polaris ? "941" : "940");
        Reply(client.Login("demo", "demo", "AUTHENTICATE_INSENSITIVE"), polaris ? "941" : "940");
        Reply(client.Custom(Login), "941");
        foreach (var ao in new[] { "", "AO|", "AODEMO|", "AOdemo|", "AODemo|", "AOOTHER|" })
        {
            var accepted = ao.Equals("AODEMO|", strict ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            var response = Reply(client.Custom($"63000{Date}          {ao}AA{PatronBarcode}|AD1234|"), "64");
            Assert.AreEqual(accepted ? "Y" : "N", Field(response, "CQ"), ao);
            Assert.AreEqual("DEMO", Field(response, "AO"));
        }
        const string book = "20000000000002";
        Reply(client.ItemCheckIn(book, Now, "UNKNOWN"), "100");
        if (strict)
        {
            Reply(client.ItemCheckIn(book, Now, "main"), "100");
            Reply(client.ItemCheckIn(book, Now, "Main"), "100");
        }
        Reply(client.ItemCheckIn(book, Now, strict ? "MAIN" : "Main"), "101YNN");
        Assert.AreEqual("MAIN", Field(Reply(client.ItemInformation(book), "1803"), "AP"));

        Reply(client.Login("demo", "demo", strict ? "WILLOW" : "willow"), "941");
        foreach (var (ap, barcode) in new[] { ("", "20000000000003"), ("AP|", "20000000000009") })
        {
            Reply(client.Custom($"09N{Date}{Date}AODEMO|{ap}AB{barcode}|"), "101YNN");
            Assert.AreEqual("WILLOW", Field(Reply(client.ItemInformation(barcode), "1803"), "AP"));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TransfersAndHoldsUseCanonicalBranches(bool polaris)
    {
        await using var server = Start();
        using var client = Connect(server, polaris ? SipProfile.Polaris : SipProfile.Standard);
        Reply(client.Login("demo", "demo", "mAin"), "941");
        const string book = "20000000000002";
        const string hold = "20000000000007";
        foreach (var barcode in new[] { book, hold })
        {
            var transfer = Reply(client.ItemCheckIn(barcode, Now, "WiLLoW"), "101YNY");
            Assert.AreEqual("3", Field(transfer, "CL"));
            Assert.AreEqual("WILLOW", Field(Reply(client.ItemInformation(barcode), "1810"), "AP"));
        }
        Reply(client.ItemCheckIn(book, Now, "main"), "101YNN");
        Assert.AreEqual("MAIN", Field(Reply(client.ItemInformation(book), "1803"), "AP"));
        var ready = Reply(client.ItemCheckIn(hold, Now, "MaIn"), "101YNY");
        Assert.AreEqual("2", Field(ready, "CL"));
        if (polaris)
        {
            Assert.AreEqual("MAIN", Field(ready, "CT"));
            Assert.AreEqual("02", Field(ready, "CV"));
        }
        Assert.AreEqual("MAIN", Field(Reply(client.ItemInformation(hold), "1808"), "AP"));
        Reply(client.ItemCheckOut(PatronBarcode, "1234", hold), "121N");
        Assert.AreEqual("MAIN", Field(Reply(client.ItemInformation(hold), "1804"), "AP"));
    }
}
