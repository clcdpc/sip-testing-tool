# SIP2 mock server

Use the mock server for local development, testing, demos, and screenshots with fictional library data. The Standard and Polaris listeners bind to IPv4 loopback, SIP2 traffic is plaintext, and authentication is intentionally permissive by default. The server keeps circulation state in memory and resets it on restart. Keep it local and use an actual library SIP server for real circulation.

## Run both profiles

Official packages cover Windows and Linux on x64 and ARM64. Extract the Windows ZIP or Linux tar.gz for your architecture, then run `./sip-mock-server` from the extracted folder. On Windows PowerShell, run `.\sip-mock-server.exe`. The executable includes .NET 10. From a source checkout with the SDK, run `dotnet run --project src/sip-mock-server` from the repository root instead.

For macOS, see the [unsupported source-build instructions](../../README.md#building-from-source-on-macos-unsupported).

| Profile | Address | Port | Desktop settings |
| --- | --- | --- | --- |
| Standard SIP2 | `127.0.0.1` | `6001` | [standard.sipc](examples/standard.sipc) |
| Polaris | `127.0.0.1` | `6002` | [polaris.sipc](examples/polaris.sipc) |

Connect to either endpoint with institution `DEMO` and terminal and login location `MAIN`. Enter any nonempty fictional SIP username and password and select **Login**. Then enter any nonempty fictional patron barcode, any PIN (or leave it blank where supported), and any nonempty fictional item barcode. Try **Patron Information**, **Item Information**, or **Checkout**. Checkout can create both records on its first request.

The default mode accepts arbitrary terminal passwords too. The importable settings and [seed data](#seed-data) are handy for richer examples. The demo SIP login is `demo` / `demo`, the optional terminal password is `desk`, and the primary patron is `10000000000001` with PIN `1234`. Item `20000000000001` starts available.

## Authentication and generated records

A valid lookup or a successful transaction can create a record for a new barcode in permissive mode. Patrons get sequential internal IDs, fictional contact details, and active registration through the local expiration day three years from creation. They start with empty accounts. Items get a fictional title, author, collection, and call number and start as available, renewable books. Both use `MAIN` as their home branch. The supplied barcode stays with the record for the run.

Each profile starts with the same seed data and shares its own loans, payments, notices, and generated records across connections. Each can retain up to 1,024 new patrons and 1,024 new items. When a limit is reached, the server refuses requests that need another record of that type and continues to serve existing records. Press Ctrl+C to stop. Restarting restores the seed data with dates relative to startup and clears generated records.

Both profiles ignore case by default for institution `AO` and branch codes in login `CP` and checkin `AP`. Replies use `DEMO`, `MAIN`, and `WILLOW`. With `--strict-auth`, enter these codes exactly as shown. Polaris authentication overrides always require exact spelling and case.

Run `./sip-mock-server --strict-auth` (Windows `.\sip-mock-server.exe --strict-auth`) to require the demo SIP login and known barcodes on all enabled profiles. In strict mode, `AC` may be omitted or blank, or set to `desk`. Patron commands check the seeded PIN or password. Notice Update uses terminal authentication. In both modes, a successful Login is required for circulation and account requests. Seeded blocks, expired registrations, lost cards, and unavailable items still affect circulation after authentication succeeds.

## Command-line options

| Option | Values and defaults |
| --- | --- |
| `--profile` | `both` (default), `standard`, `polaris` |
| `--standard-port` | `6001` by default. Use `0` for an OS-assigned port shown at startup. |
| `--polaris-port` | `6002` by default. Use `0` for an OS-assigned port shown at startup. |
| `--strict-auth` | Require seeded credentials and records. The default is permissive. |
| `--encoding` | `UTF-8` (default), `ISO-8859-1`, `US-ASCII`, `Windows-1252`, `UTF-16`, `UTF-16BE` |
| `--delimiter` | `|` by default. Also accepts `^`, `~`, and `;`. Quote the delimiter in the shell. |
| `--log` | `quiet`, `normal` (default), `verbose`. Verbose adds connection events. |
| `--fault` | `none` (default), `bad-checksum`, `disconnect`. See [Fault simulation](#fault-simulation). |
| `--help` or `-h` | Show command-line usage and exit successfully without starting listeners. |
| `--version` | Show the version with any prerelease suffix and exit successfully without starting listeners. |

For example, start only Polaris on port 6302.

```sh
./sip-mock-server --profile polaris --polaris-port 6302
```

The desktop uses `|` for requests and inspection. Use the default delimiter in the desktop walkthrough. The console runner can use a different separator via `FieldTerminator` on each command with tagged fields. Set the client and server to the same encoding. US-ASCII replaces unrepresentable characters with `?` in outgoing text.

Both listeners bind to IPv4 loopback. SIP messages are plaintext. Use fictional identifiers and credentials for local simulations and screenshots. Transaction logs report the profile, command, and outcome.

## Seed data

**Fernwater Library** has a Main branch (`MAIN`) and Willow Annex (`WILLOW`). Patron addresses are in fictional Fernwater, `ZZ 00000`. Email addresses use `fernwater.example`, and telephone numbers use the reserved `202-555-01xx` range.

| Patron | Barcode | Polaris username | PIN or password | Starting account |
| --- | --- | --- | --- | --- |
| Nora Vélin | `10000000000001` | `nvelin` | `1234` | Three loans, one overdue, one ready hold, one waiting hold, $20.89 due |
| Eli Ternwell | `10000000000002` | `eternwell` | `2345` | Active account with no loans, holds, or fees |
| Inés Alderwick | `10000000000003` | `ialderwick` | `3456` | Expired registration |
| Rowan Fenlow | `10000000000004` | `rfenlow` | `4567` | Blocked circulation, card reported lost flag clear |
| Mira Thistledown | `10000000000005` | `mthistledown` | `5678` | $7.25 credit visible as `DB7.25` with EnvisionWare, waiting hold |
| Devon Brambletide | `10000000000006` | `dbrambletide` | `Juniper6` | Mixed renewal eligibility and an overdue recall |
| Avery Sedgewick | `10000000000007` | `asedgewick` | `6789` | Card reported lost, borrowing and renewals denied |
| Robin Ashgrove | `10000000000008` | `rashgrove` | `8901` | $2.00 registration fee (type `01`, ID `2516043`) with no associated item |

| Item | Barcode | Home / collection | Starting status |
| --- | --- | --- | --- |
| The Glass Orchard | `20000000000001` | `MAIN` / FIC | Available |
| A Cartographer of Rain | `20000000000002` | `MAIN` / FIC | Checked out to Nora, renewable |
| Letters from the Reed House | `20000000000003` | `WILLOW` / MEM | Checked out to Nora, overdue |
| The Lantern Index | `20000000000004` | `MAIN` / REF | On the hold shelf for Nora |
| Far Shore Almanac | `20000000000005` | `WILLOW` / LOC | Missing |
| The Quiet Signal | `20000000000006` | `WILLOW` / AUD | Available audio tape, $2.50 rental fee (type `06`) |
| Small Museums of Snow | `20000000000007` | `WILLOW` / ART | Checked out to Devon, waiting hold for Nora at `MAIN` |
| Notes from a Moth Garden | `20000000000008` | `MAIN` / NAT | Checked out to Nora. On return, it goes on the `MAIN` hold shelf for Mira. |
| Moss at the Edge of Town | `20000000000009` | `WILLOW` / NAT | Checked out to Devon, renewable |
| Field Guide to Paper Kites | `20000000000010` | `WILLOW` / CRA | Checked out to Devon, recalled and ineligible for renewal |
| Atlas of Unbuilt Bridges | `20000000000011` | `WILLOW` / ENG | Available book with CD |

| Nora’s fee ID | Fee type | Amount | Related item |
| --- | --- | --- | --- |
| `2516041` | `04` Overdue | $5.00 | Letters from the Reed House |
| `2516042` | `07` Replacement | $15.89 | Far Shore Almanac |

## Commands and simulation rules

Both ports implement Login (`93/94`), SC/ACS Status (`99/98`), Patron Status (`23/24`), Patron Information (`63/64`), Item Information (`17/18`), Checkout (`11/12`), Checkin (`09/10`), Renew (`29/30`), Renew All (`65/66`), Fee Paid (`37/38`), End Session (`35/36`), and Resend (`97/96`). The Polaris port also implements Notice Update (`43/44`). ACS Status advertises the 16 standard `BX` positions, which have no position for Notice Update. The server ignores unsupported commands and leaves the connection open. A desktop request for an unsupported command therefore waits for its transaction timeout.

- **Login and identification.** ACS Status and Resend are available before login. Other commands require a successful `93` using algorithm `0` for both credentials and institution `DEMO` on the request. Login accepts a blank location or a demo branch, and Polaris accepts the `CP` overrides below. End Session leaves the terminal logged in. ACS Status accepts versions 2.00 and newer and replies with 2.00. Status and language inputs are accepted, with English screen messages and a simulated receipt line for overdue returns.
- **Patron Information.** The six counts report ready holds, overdue items, all loans, outstanding fine entries, recalls, and waiting holds. Choose a summary to get its details. `BP` and `BQ` are inclusive and one-based. Standard fills omitted endpoints with the start or end of the list. Polaris needs both to emit detail rows. Look at `BL`, `CQ`, and the status flags together. Only a reported lost card sets the fifth status flag. Account details and account-specific flags require terminal and patron authentication.
- **Account eligibility.** Patron Status and Patron Information report the limits used for online Checkout, Renew, and Renew All. At six loans, the server denies new online checkouts. Three overdue items or $30 in outstanding fees deny online borrowing and renewal. Expired registration, a circulation block, and a reported lost card deny borrowing, renewal, recall, and hold privileges. The circulation limits leave recall and hold privileges available. Renewal denial describes the account. Each loan still has its own renewal rules.
- **Loans and renewals.** Registration is current through the expiration day. A loan defaults to 21 calendar days and can be renewed once. A default renewal extends the later of the current due date and the effective transaction date by 21 calendar days. Checkout and Renew accept explicit due dates. A due date must follow the effective transaction date and fall within one year of the server date. A renewal must also extend the current due date. Renew All lists renewed items in `BM` and unrenewed items with their reasons in `BN`. A request-level refusal after authentication lists every outstanding loan as unrenewed. Loan details require successful terminal and patron authentication. Missing items, items in transit, and another patron’s held items are unavailable for checkout. A hold, recall, or prior renewal can prevent renewal. The mock library renews only for the borrower, including when third-party renewal is permitted by the terminal. Renew can look up by the exact title if `AB` is omitted. Checkout with renewal allowed can also renew a loan for its borrower.
- **Returns and offline reports.** `AP` chooses the return branch. Blank `AP` falls back to the login branch, with `MAIN` as the default. `CH` is stored on successful checkout, renewal, or return. The explicit return date determines whether to add a flat $0.50 overdue charge (type `04`) and when a five-day hold pickup window ends. The pickup date is informational and the hold stays reserved until checkout or reset. No-block checkout and renewal reports use registration, circulation block, and lost-card status at the time of reporting. They can be recorded even when the patron has reached the online loan, overdue, or fee limits. Authentication, item availability, and borrower checks still apply. No-block mode accepts already-received returns and records rental charges without requiring `BOY`. `BIY` receives a refusal without undoing a previous operation.
- **Circulation order.** Each item keeps the latest successful circulation second in memory per profile and across reconnections. Seeded loans start at their checkout date and the seeded ready hold starts at its placement on the shelf. Items with no dated activity accept valid historical reports. No-block reports use the request transaction date for ordering and for the effective date of a checkout or renewal. Online activity, including successful Renew All items, uses server processing time. The explicit return date can be backdated within the loan period. On an offline checkin, the return date must be at or before the scan time. Older offline reports receive a refusal before changing the item. Within one second, distinct offline checkout, renewal, and checkin actions can proceed once each. A checkout that renews a loan counts as both checkout and renewal. A checkin at a second branch can proceed in that second when it receives a transfer at its destination. Accepted online actions also count toward these offline limits. The mock allows five minutes of clock skew and keeps the latest recorded second if the server clock is behind an accepted report. Restarting the mock resets this state.
- **Timestamps.** An explicit SIP2 zone letter specifies a fixed UTC offset. The server compares instants for circulation and notice ordering, same-second conflicts, clock skew, and loan and return validation. A blank zone uses the server’s local timezone. In a repeated hour, the mock assumes the later occurrence. Include a zone letter to distinguish the two occurrences. The shared client uses UTC (`Z`) for automatically generated checkin timestamps in a repeated hour. A request with an unzoned timestamp in a skipped hour receives a malformed-frame response (`96`). Response headers use server-local time. Loan due dates, hold pickup dates, and recall dates in a repeated hour use UTC (`Z`). Default loan periods, registration expiration, hold pickup, and demonstration dates use the local calendar. Generated loan, pickup, and recall dates that land in a skipped hour move forward by the gap.
- **Fees.** Rentals use type `06` and require `BOY` during online checkout and renewal. Item Information uses its fixed **Fee type** field, and Checkout and Renew report rentals in `BT`. Payments use USD and methods `00` (cash), `01` (Visa), or `02` (credit card). `CG` selects one fee of the specified type. Without it, the specified fee type is paid oldest first. The mock allows fee type `01` (Other / unknown) to pay across types. Invalid or excessive payments leave balances intact. For a supplied `BK`, the mock echoes it and recognizes identical payment retries per patron. A reused reference with different payment data is refused. Each patron can retain up to 1,024 references per run. The separate credit balance is informational.
- **Wire behavior.** Connections accept CR and an optional following LF, and support successive commands. Error detection follows the first valid transaction. With checksums enabled, a validated `AY` is echoed, sequence digits wrap, and an exact replay returns the cached reply. The `96/97` resend messages carry `AZ` in checksummed sessions and omit `AY`. An explicit `97` returns the cached reply on that connection and keeps the sequence counter in place. Malformed frames receive `96`. Oversized frames close the connection. Limits are 16 KiB per request including CR, 255 characters per tagged field, and 32 concurrent connections per profile. Idle or stalled connections close after a five-minute transaction deadline.

The standard layouts follow the [3M SIP2 specification](https://developers.exlibrisgroup.com/wp-content/uploads/2020/01/3M-Standard-Interchange-Protocol-Version-2.00.pdf).

## Polaris extensions

The wire formats follow the repository’s [field dictionary](https://github.com/clcdpc/sip-testing-tool/blob/master/examples/field-definitions.example.json) and [Polaris inspector](https://github.com/clcdpc/sip-testing-tool/blob/master/src/sip-core/Inspection/SipLogFields.Polaris.cs). The rules below describe the mock implementation of that subset.

| Message | Fields and behavior |
| --- | --- |
| Login `93` | `VP` selects the vendor for the connection. Omitted, explicit `SIP`, and unrecognized values use `SIP`. In strict mode, `CPAUTHENTICATE` uses a case-sensitive patron PIN or password comparison, as does a branch login. `CPAUTHENTICATE_INSENSITIVE` uses case-insensitive comparison. Permissive mode accepts both overrides. The legacy `CV` login field is ignored. |
| Patron Status `24` and Patron Information `64` | Authenticated username requests return the resolved barcode in `AA` and `PB`. `PC` is the internal patron ID. `FA` shows accrued fines on current overdue loans. `BV` shows unpaid posted charges. Both use two decimal places. |
| Patron Information `64` | `BC` is a SIP birth date, `PX` is expiration at local end of day, and `PY` indicates expiry. `PA`, `PE`, `PS`, `PZ`, and `U1`–`U5` expose the mock patron code, home branch, statistical class, postal code, and library attributes. Registration starts at creation for generated patrons, two years before startup for active seeded patrons, and four years before startup for the expired patron. It expires after three years. |
| EnvisionWare `64` | `DB` reports the patron's available credit with two decimal places. `SI` repeats `PC`. The mock checks expiration (`PY`) for every vendor, even when a live server might skip the check. |
| Checkin `10` | `CV` is two spaces for a normal return, `01` for a hold at another branch, `02` for a local hold, or `04` for a transfer to the home branch. `CR` and `CS` carry collection and call number. `CT`, `CY`, and `DA` describe the next hold when present. |
| Notice Update `43/44` | Records delivery status, date, medium, type, and optional `DE` comment for the referenced patron and item. The most recent delivery date wins for each patron, item, medium, and type. The mock uses `44Y` for an accepted update and `44N` for a refusal, with an `AF` message when a generation limit is reached. `BK`, when present, is echoed unchanged as opaque data. Polaris’s actual result codes and the business meaning of `BK` are unconfirmed. |
| Deposit activity `41/42` | Interactive support is deferred because request `41` has an unconfirmed layout. The existing inspector understands the known response fields `AA`, `DB`, and `TX`. The analyzed build emitted literal `TX0`, whose broader meaning is unconfirmed. |

The mock uses its flat $0.50 late charge for each currently overdue loan in `FA`. A late checkin removes that loan from `FA` and posts the charge to `BV`. Paying posted charges reduces `BV` without changing `FA`. For example, Nora starts with `FA0.50` and `BV20.89`. Actual accrual rules depend on the library.

### Fine-entry formats

Select **Fine items** with `BP` set to `1` and `BQ` set to `5`. `AV` is a standard SIP2 field, so both profiles return it. The standard port uses simple text such as `Overdue charge $5.00`. The Polaris port emits repeated entries in these layouts.

| Login vendor | Mock `AV` layout | First seeded entry |
| --- | --- | --- |
| `SIP` (default) | Transaction ID and amount | `2516041 $5.00` |
| `COMPRISE`, `ENVISIONWARE`, `ITG` | Transaction ID, amount, quoted transaction type and description, then barcode and title if applicable | `2516041 $5.00 "Charge Overdue charge" 20000000000003 Letters from the Reed House` |
| `3M` | Amount followed by the description and any title | `5.00 Overdue charge Letters from the Reed House` |

These mock layouts match the responses observed on one Polaris installation. Other installations may differ. Try Robin's account for a charge without an item. The detailed profiles return `2516043 $2.00 "Charge Registration fee"` and 3M returns `2.00 Registration fee`.

## Screenshot walkthrough

1. Run the server with default settings. In the desktop app, choose **Settings → Import settings** and load [standard.sipc](examples/standard.sipc), then select **Connect** and **Login**. Run **ACS Status**. Hover over a position in `BX` and click **+** on the response to see supported and unsupported flags in the expanded table.
2. Run **Patron information** for Nora (`10000000000001`, PIN `1234`). Select **Charged items** and leave `BP`/`BQ` at `1`/`5` to display repeating `AU` entries. Select **Fine items** to see standard `AV` entries. Run **Patron status** for Rowan (`10000000000004`, PIN `4567`) and Avery (`10000000000007`, PIN `6789`). Both show borrowing and renewal denied. Hover over the fifth flag to see **Card reported lost** clear for Rowan and set for Avery. Restore Nora’s barcode and PIN afterward.
3. Run **Item information** for `20000000000001`. Use the fixed field tooltip on **Circulation status** to show **Available**. Run **Checkout** with Nora, then repeat **Item information** and **Patron information → Charged items** to see the new loan. Run **Renew** with the optional due date unchecked, inspect the updated `AH`, then run **Checkin** at `MAIN`. To show a refusal, attempt to check out missing item `20000000000005` and inspect its `AF` message. Run **Item information** for `20000000000006` and inspect **Fee type** to see `06` (Rental).
4. Import [polaris.sipc](examples/polaris.sipc), connect to port `6002`, log in with the included **COMPRISE** vendor, and run **ACS Status**. For Nora, run **Patron information → Fine items** with `BP=1`, `BQ=5`. Open the `64` response’s **+** table and look for `BC`, `PX`, `U1`–`U5`, and the two detailed `AV` entries with six child rows each. Hover over the `AV` identifier for the inline breakdown. The standard port’s `64` offers a direct comparison.
5. Log in again on port `6002` with vendor **3M**, then **SIP**, rerunning **Fine items** after each login. The `AV` child rows change with the vendor. Try **ENVISIONWARE** and Mira (`10000000000005`, PIN `5678`) to show `DB7.25` and `SI`. Type `nvelin` as the patron identifier with PIN `1234` to show `PB` resolving the barcode.
6. For a Polaris checkin alert, return `20000000000007` first at `WILLOW`, then at `MAIN`. Both `10` messages show collection and call number. `CV` changes from `01` to `02`, and `CT`, `CY`, and `DA` name the hold pickup and patron. For a fee change, pay $2.00 using fee type `04`, fee ID `2516041`, and transaction ID `demo-payment`. Pay $3.00 using fee type `07`, fee ID `2516042`, and transaction ID `demo-replacement`. Use payment type `00` for both. Refresh Nora’s **Fine items** on the same port to see $3.00 overdue and $12.89 replacement balances.

## Fault simulation

Faults are opt-in and apply to the first successful Checkout on each connection. Both run after the loan is committed, so you can inspect the item afterward to resolve the outcome.

| Option | Effect |
| --- | --- |
| `--fault bad-checksum` | Sends an invalid response checksum for the checkout on a checksummed connection. A `97` or exact request replay can retrieve the intact cached reply. |
| `--fault disconnect` | Closes that connection before sending the checkout reply. Reconnect and run Item Information to see the recorded loan. |

To demonstrate recovery in the console runner, add a command with `Method` set to `97` and empty fixed and variable fields immediately after Checkout. The Checkout channel still reports the invalid checksum. The Resend channel can report success for the intact cached response, and the next ordinary command continues in sequence.

To upgrade, stop the server, extract a newer package into a fresh directory, and start the new executable with your chosen options. From a source checkout, run the integration suite with `dotnet test tests/sip-mock-server-tests/sip-mock-server-tests.csproj --configuration Release`. The toolkit source is available from [GitHub Releases](https://github.com/clcdpc/sip-testing-tool/releases). This archive includes the toolkit license and the bundled .NET runtime notices.
