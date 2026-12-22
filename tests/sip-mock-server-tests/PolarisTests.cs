using Clc.Sip.Helpers;
using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class PolarisTests
{
    [TestMethod]
    [DataRow("", 2)]
    [DataRow("SIP", 2)]
    [DataRow("ITG", 6)]
    [DataRow("ENVISIONWARE", 6)]
    [DataRow("COMPRISE", 6)]
    [DataRow("3M", 2)]
    [DataRow("unknown-vendor", 2)]
    public async Task VendorProfilesProduceFineEntriesTheExistingInspectorDecodes(string vendor, int parts)
    {
        await using var server = Start();
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Login("demo", "demo", "MAIN", vendor), "941");
        var response = Reply(client.PatronInformation("NVELIN", "1234", "fine"), "64");
        Assert.AreEqual(PatronBarcode, Field(response, "AA"));
        Assert.AreEqual(PatronBarcode, Field(response, "PB"));
        Assert.AreEqual("42001", Field(response, "PC"));
        Assert.AreEqual("20.89", Field(response, "BV"));
        Assert.AreEqual("0.50", Field(response, "FA"));
        Assert.AreEqual("1987-04-18", Fields(response, "BC").Single().Meaning);
        Assert.AreEqual("20271020    235959", Field(response, "PX"));
        Assert.AreEqual("N", Field(response, "PY"));
        CollectionAssert.AreEqual(new[] { "1", "MAIN", "Eastbank", "00000", "Friends of Fernwater", "Adult services", "English", "YES Computer Access", "Email reminders" },
            new[] { "PA", "PE", "PS", "PZ", "U1", "U2", "U3", "U4", "U5" }.Select(id => Field(response, id)).ToArray());

        var fines = Fields(response, "AV");
        Assert.HasCount(2, fines);
        string[] first = parts switch
        {
            2 when vendor == "3M" => ["5.00", "Overdue charge Letters from the Reed House"],
            2 => ["2516041", "$5.00"],
            _ => ["2516041", "$5.00", "Charge", "Overdue charge", "20000000000003", "Letters from the Reed House"]
        };
        CollectionAssert.AreEqual(first, fines[0].Children!.Select(child => child.Value).ToArray());
        Assert.HasCount(parts, fines[1].Children!);
        StringAssert.Contains(fines[1].Value, vendor == "3M" ? "15.89 Replacement charge" : "$15.89");
        var slice = Reply(client.PatronInformation(PatronBarcode, "1234", "fine", "2", "2"), "64");
        Assert.AreEqual(fines[1].Value, Field(slice, "AV"));

        var registration = Reply(client.PatronInformation("10000000000008", "8901", "fine"), "64");
        Assert.AreEqual("0.00", Field(registration, "FA"));
        Assert.AreEqual("2.00", Field(registration, "BV"));
        var expected = vendor switch
        {
            "3M" => "2.00 Registration fee",
            "COMPRISE" or "ENVISIONWARE" or "ITG" => "2516043 $2.00 \"Charge Registration fee\"",
            _ => "2516043 $2.00"
        };
        Assert.AreEqual(expected, Field(registration, "AV"));

        if (vendor == "ENVISIONWARE")
        {
            Assert.AreEqual("42001", Field(response, "SI"));
            Assert.AreEqual("0.00", Field(response, "DB"));
            var credit = Reply(client.PatronInformation("10000000000005", "5678"), "64");
            Assert.AreEqual("7.25", Field(credit, "DB"));
            Assert.AreEqual("0.00", Field(credit, "BV"));
        }
        else
        {
            Assert.IsEmpty(Fields(response, "SI"));
            Assert.IsEmpty(Fields(response, "DB"));
        }
    }

    [TestMethod]
    public async Task LoginOverridesAreConnectionScopedAndRequirePatronAuthentication()
    {
        await using var server = Start(EphemeralPorts with { StrictAuth = true });
        using var sensitive = Connect(server, SipProfile.Polaris);
        using var insensitive = Connect(server, SipProfile.Polaris);
        Reply(sensitive.Login("demo", "demo", "AUTHENTICATE", "3M"), "941");
        Reply(insensitive.Login("demo", "demo", "AUTHENTICATE_INSENSITIVE", "COMPRISE"), "941");
        var refusal = Reply(sensitive.PatronInformation("dbrambletide", "juniper6"), "64YYYY");
        Assert.AreEqual("N", Field(refusal, "CQ"));
        Assert.IsEmpty(Fields(refusal, "PB"));
        Assert.AreEqual("Y", Field(Reply(sensitive.PatronInformation("dbrambletide", "Juniper6"), "64"), "CQ"));
        Assert.AreEqual("N", Field(Reply(insensitive.PatronInformation("dbrambletide", ""), "64YYYY"), "CQ"));
        var accepted = Reply(insensitive.PatronStatus("dbrambletide", "juniper6"), "24");
        Assert.AreEqual("Y", Field(accepted, "CQ"));
        Assert.AreEqual("10000000000006", Field(accepted, "AA"));
        Assert.AreEqual("10000000000006", Field(accepted, "PB"));
        Assert.IsEmpty(Fields(accepted, "PX"));
        var flag = SipLogFields.DescribeMessage(accepted).Fields.Single(field => field.Name == "Patron status").Children!;
        Assert.AreEqual("Y", flag[12].Value);
        Assert.AreEqual(" ", flag[0].Value);
        Assert.AreEqual("Y", Field(Reply(insensitive.PatronInformation("ialderwick", "3456"), "64YYYY"), "PY"));

        Assert.HasCount(2, Fields(Reply(sensitive.PatronInformation(PatronBarcode, "1234", "fine"), "64"), "AV")[0].Children!);
        Assert.HasCount(6, Fields(Reply(insensitive.PatronInformation(PatronBarcode, "1234", "fine"), "64"), "AV")[0].Children!);
        Reply(insensitive.Login("demo", "wrong", "MAIN"), "940");
        Reply(insensitive.PatronInformation(PatronBarcode, "1234"), "64YYYY");
        Reply(insensitive.Custom("9300CNdemo|COdemo|CPMAIN|CVCOMPRISE|"), "941");
        Assert.HasCount(2, Fields(Reply(insensitive.PatronInformation(PatronBarcode, "1234", "fine"), "64"), "AV")[0].Children!);

        using var standard = Connect(server);
        Reply(standard.Login("demo", "demo", "AUTHENTICATE_INSENSITIVE"), "940");
        Reply(standard.Login("demo", "demo", "MAIN", "COMPRISE"), "941");
        Assert.AreEqual("N", Field(Reply(standard.PatronInformation("nvelin", "1234"), "64YYYY"), "BL"));
        var baseline = Reply(standard.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        foreach (var field in new[] { "FA", "PC", "PB", "BC", "PX", "PY", "PA", "PE", "PS", "PZ", "U1", "U2", "U3", "U4", "U5", "DB", "SI" })
        {
            Assert.IsEmpty(Fields(baseline, field), field);
        }
        Assert.HasCount(2, Fields(baseline, "AV"));
    }

    [TestMethod]
    public async Task CheckinRoutesHoldsAndTransfersWithMessageSpecificFields()
    {
        await using var server = Start();
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Login("demo", "demo"), "941");
        const string holdItem = "20000000000007";
        var transfer = Reply(client.ItemCheckIn(holdItem, Now, "WILLOW"), "101YNY");
        Assert.AreEqual("01", Field(transfer, "CV"));
        StringAssert.Contains(Fields(transfer, "CV").Single().Meaning, "Hold for another library");
        Assert.AreEqual("MAIN", Field(transfer, "CT"));
        Assert.AreEqual(PatronBarcode, Field(transfer, "CY"));
        Assert.AreEqual("Nora Vélin", Field(transfer, "DA"));
        Assert.AreEqual("10000000000006", Field(transfer, "AA"));
        Assert.AreEqual("ART", Field(transfer, "CR"));
        Assert.AreEqual("708 CLO", Field(transfer, "CS"));
        Assert.AreEqual("3", Field(transfer, "CL"));
        Reply(client.ItemInformation(holdItem), "1810");

        var ready = Reply(client.ItemCheckIn(holdItem, Now, "MAIN"), "101YNY");
        Assert.AreEqual("02", Field(ready, "CV"));
        Assert.AreEqual("2", Field(ready, "CL"));
        var info = Reply(client.ItemInformation(holdItem), "1808");
        Assert.AreEqual("20261025    121500", Field(info, "CM"));
        Assert.IsEmpty(Fields(info, "CV"));
        Assert.HasCount(2, Fields(Reply(client.PatronInformation(PatronBarcode, "1234", "hold"), "64"), "AS"));
        Assert.IsEmpty(Fields(Reply(client.PatronInformation(PatronBarcode, "1234", "unavail"), "64"), "CD"));
        Reply(client.ItemCheckOut(PatronBarcode, "1234", holdItem), "121N");
        Assert.AreEqual("0", Field(Reply(client.ItemInformation(holdItem), "1804"), "CF"));

        Assert.AreEqual("04", Field(Reply(client.ItemCheckIn("20000000000002", Now, "WILLOW"), "101YNY"), "CV"));
        Assert.AreEqual("  ", Field(Reply(client.ItemCheckIn("20000000000002", Now, "MAIN"), "101YNN"), "CV"));
        using var standard = Connect(server);
        Reply(standard.Login("demo", "demo"), "941");
        var standardTransfer = Reply(standard.ItemCheckIn(holdItem, Now, "WILLOW"), "101YNY");
        Assert.AreEqual("3", Field(standardTransfer, "CL"));
        foreach (var field in new[] { "CV", "CR", "CS", "CT", "CY", "DA" })
        {
            Assert.IsEmpty(Fields(standardTransfer, field));
        }
    }

    [TestMethod]
    public async Task AnotherOverdueLoanIncreasesAccruedFinesWithoutPostingACharge()
    {
        var clock = new TestClock();
        await using var server = Start(clock: clock);
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Login("demo", "demo", "MAIN", "ENVISIONWARE"), "941");
        var before = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        Assert.AreEqual("0.50", Field(before, "FA"));
        Assert.AreEqual("20.89", Field(before, "BV"));

        clock.Current = Now.AddDays(8);
        var after = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        Assert.AreEqual("1.00", Field(after, "FA"));
        Assert.AreEqual(Field(before, "BV"), Field(after, "BV"));
        CollectionAssert.AreEqual(Fields(before, "AV").Select(field => field.Value).ToArray(),
            Fields(after, "AV").Select(field => field.Value).ToArray());
    }

    [TestMethod]
    public async Task NoticeDeliveryAndFeeChangesUsePolarisWireConventions()
    {
        await using var server = Start(EphemeralPorts with { StrictAuth = true });
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Login("demo", "demo", "MAIN", "ENVISIONWARE"), "941");
        var notice = Reply(client.NotificationUpdate(NoticeStatus.SuccessfulDelivery, Now, NoticeMedium.Email, NotificationType.Hold,
            PatronBarcode, ItemBarcode, "Demo delivery", "desk"), "44Y");
        Assert.AreEqual(PatronBarcode, Field(notice, "AA"));
        Assert.IsEmpty(Fields(notice, "BK"));
        var older = client.NotificationUpdate(NoticeStatus.UnsuccessfulDelivery, Now.AddMinutes(-1), NoticeMedium.Email,
            NotificationType.Hold, PatronBarcode, ItemBarcode);
        Reply(older, "44N");
        Reply(client.NotificationUpdate(NoticeStatus.InterceptedRejected, Now.AddMinutes(-2), NoticeMedium.SMS,
            NotificationType.Hold, PatronBarcode, ItemBarcode), "44Y");
        Reply(client.NotificationUpdate(NoticeStatus.SuccessfulDelivery, Now, NoticeMedium.Email,
            (NotificationType)999, PatronBarcode, ItemBarcode), "44N");

        var echoed = Reply(client.Custom($"4301{Date}{Date}004003AODEMO|AA{PatronBarcode}|AB{ItemBarcode}|BKopaque demo value|"), "44Y");
        Assert.AreEqual("opaque demo value", Field(echoed, "BK"));
        StringAssert.Contains(Fields(echoed, "BK").Single().Description, "unchanged");
        Reply(client.NotificationUpdate(NoticeStatus.SuccessfulDelivery, Now, NoticeMedium.Email,
            NotificationType.Hold, PatronBarcode, "unknown-item"), "44N");

        Reply(client.FeePaid(4, 0, 2.25m, PatronBarcode, "1234", feeIdentifier: "2516041"), "38Y");
        var info = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        Assert.AreEqual("18.64", Field(info, "BV"));
        Assert.AreEqual("0.50", Field(info, "FA"));
        Assert.AreEqual("$2.75", Fields(info, "AV")[0].Children![1].Value);
        var status = Reply(client.PatronStatus(PatronBarcode, "1234"), "24");
        Assert.AreEqual("0.50", Field(status, "FA"));
        Assert.IsEmpty(Fields(status, "DB"));

        Reply(client.ItemCheckIn("20000000000003", Now, "WILLOW"), "101YNN");
        var returned = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        Assert.AreEqual("0.00", Field(returned, "FA"));
        Assert.AreEqual("19.14", Field(returned, "BV"));
        Assert.AreEqual("$3.25", Fields(returned, "AV")[0].Children![1].Value);
    }
}
