using System.Text.RegularExpressions;

namespace Clc.Sip.Helpers;

public static partial class SipLogFields
{
    // Sources supplied with this change:
    // - SIP Message Documentation (July 2010), pp. 2-4.
    // - RPA via SIP for Vendors 2012, Polaris extensions and AV Field Format table.
    // - Polaris_SIP2_Custom_Extensions_8.1_Updated.pdf, revised 23 October 2026,
    //   sections 2-5 (pp. 2-5), for SIPService.exe 8.1.7065.1. This is an unofficial,
    //   binary-derived reference: monetary units, processing gates and unproven
    //   business meanings remain qualified rather than inferred from tag names.
    // SIPService 8.1.7065.1 truncates FA to Int32 and emits DB as a signed
    // integer (CreditBalance). Neither establishes a currency scale. The mock
    // uses cents by convention. Polaris PAPI's decimal balances are a separate API.
    // EnvisionWare SI duplicates PC. Deposit responses can omit DB until patron
    // data is refreshed. TX was always 0, with no established result mapping.
    // Notice BK is copied verbatim, with no evidence of a generated notice ID.
    // The historical references differ on COMPRISE/3M profiles, so identify AV layouts from
    // their value syntax rather than assuming a format from a profile alone.
    private static SipLogDetail ReadPolarisDetail(string messageId, string identifier, string value, int offset)
    {
        if (messageId is "24" or "64")
        {
            var patronField = identifier switch
            {
                "FA" => Field("Accrued fines total", "The patron's total outstanding fines, expressed in cents."),
                "PC" => Field("Internal patron ID", "The numeric ID Polaris assigns to the patron, separate from the barcode."),
                "PB" => Field("Resolved patron barcode", "The patron's barcode, even when they signed in with a username."),
                _ => null
            };
            if (patronField != null) { return patronField; }
        }
        if (identifier == "DB" && messageId is "42" or "64")
        {
            return Field("Patron credit balance", messageId == "64"
                ? "The patron's available credit balance, expressed in cents. Polaris includes this field for EnvisionWare clients."
                : "The patron's available credit balance, expressed in cents. Polaris may omit it until the patron record is refreshed.");
        }
        if (identifier == "SI" && messageId == "64")
        {
            return Field("Internal patron ID", "The patron's Polaris ID for EnvisionWare clients. It matches PC.");
        }
        if (identifier == "TX" && messageId == "42")
        {
            return Field("Deposit response value", "A value returned with deposit account activity. A zero alone does not confirm success.");
        }
        if (identifier == "AA" && messageId == "42")
        {
            return new(offset, value.Length + 2, "AA · Patron identifier", "Copied from the deposit-account activity request (41).", value);
        }
        if (identifier == "BK" && messageId is "43" or "44")
        {
            return Field(messageId == "44" ? "Echoed request value" : "Notice request value",
                "Polaris returns the value from the notice request (43) unchanged in the response (44).");
        }
        if (identifier == "AV" && messageId == "64")
        {
            return ReadFineEntry(value, offset);
        }
        if (identifier == "CV" && messageId == "93")
        {
            return new(offset, value.Length + 2, "CV · Vendor profile (legacy Polaris)", "Polaris 3.6 used CV for the login vendor profile. Use VP on later versions.", value);
        }
        if (identifier == "CP" && messageId == "93" && value is "AUTHENTICATE" or "AUTHENTICATE_INSENSITIVE")
        {
            return new(offset, value.Length + 2, "CP · Location code", "Overrides how Polaris checks the patron's PIN or password.", value,
                value == "AUTHENTICATE" ? "Require case-sensitive patron PIN/password authentication." :
                "Require case-insensitive patron PIN/password authentication.");
        }
        if (identifier == "AA" && messageId is "63" or "64")
        {
            return new(offset, value.Length + 2, "AA · Patron identifier", messageId == "63" ?
                "The patron's barcode or, on Polaris, their username." :
                "Polaris returns the patron's barcode even if the request used a username.", value);
        }
        return null;

        SipLogDetail Field(string name, string description) => new(offset, value.Length + 2, identifier + " · " + name + " (Polaris)", description, value);
    }

    private static SipLogDetail ReadFineEntry(string value, int offset)
    {
        var match = FineTransaction().Match(value);
        var children = new List<SipLogDetail>();
        string format;
        if (match.Success)
        {
            AddPart(match.Groups["id"], "Fine transaction ID");
            AddPart(match.Groups["amount"], "Outstanding amount", "Unpaid balance for this entry.");
            format = "Polaris lists the fine transaction ID before the outstanding amount.";
            var extra = match.Groups["extra"];
            if (extra.Success && extra.Length > 0)
            {
                var details = FineItemDetails().Match(extra.Value);
                if (details.Success)
                {
                    format = "Polaris includes fee and item details after the outstanding amount.";
                    AddPart(details.Groups["type"], "Fine type", relativeOffset: extra.Index);
                    AddPart(details.Groups["description"], "Fee description", relativeOffset: extra.Index);
                    AddPart(details.Groups["barcode"], "Related item barcode", relativeOffset: extra.Index);
                    AddPart(details.Groups["title"], "Related item title", "Polaris may shorten the title to 80 characters.", extra.Index);
                }
                else
                {
                    AddPart(extra, "Additional fine data", "The remaining text has no recognized field boundaries.");
                }
            }
        }
        else
        {
            match = FineAmountFirst().Match(value);
            if (!match.Success)
            {
                return null; // Keep other servers' AV formats intact.
            }
            // Polaris 3M post-4.1 layout.
            format = "The Polaris 3M format lists the amount first and combines the fee description and title.";
            AddPart(match.Groups["amount"], "Outstanding amount", "Unpaid balance for this entry.");
            AddPart(match.Groups["type"], "Fine type");
            // The reference specifies a combined description/title without a
            // delimiter between them. Keep that text together.
            AddPart(match.Groups["description"], "Fee description / title");
        }
        return new(offset, value.Length + 2, "AV · Fine item details", format, value, Children: children);

        void AddPart(Group part, string name, string description = "", int relativeOffset = 0)
        {
            if (part.Success)
            {
                children.Add(new(offset + 2 + relativeOffset + part.Index, part.Length, name, description, part.Value));
            }
        }
    }

    [GeneratedRegex("""\A(?<id>[0-9]+) +(?<amount>\$-?[0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?)(?: +(?<extra>.*))?\z""", RegexOptions.CultureInvariant)]
    private static partial Regex FineTransaction();

    [GeneratedRegex("""\A"(?<type>[^" ]+)(?: +(?<description>[^"]*))?" +(?<barcode>[^ ]+)(?: +(?<title>.*))?\z""", RegexOptions.CultureInvariant)]
    private static partial Regex FineItemDetails();

    [GeneratedRegex("""\A(?<amount>\$?-?[0-9]+(?:,[0-9]{3})*\.[0-9]{2}) +(?<type>[^ ]+) +(?<description>.+)\z""", RegexOptions.CultureInvariant)]
    private static partial Regex FineAmountFirst();
}
