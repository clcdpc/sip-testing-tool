# SIP Testing Tool

SIP Testing Tool is a toolkit for interactive SIP2 testing, scripted checks, and local simulation. The desktop app, SIP Console, and SIP Mock Server are separate downloads in the same release. Official binary distributions and automated testing cover Windows and Linux on x64 and ARM64. [GitHub Releases](https://github.com/clcdpc/sip-testing-tool/releases)

The download page provides permanent links to the latest stable packages. During the rollout, existing desktop links continue to work and command-line links appear as their assets become available in the latest stable release. [Download page](https://siptool.clcohio.org/) · [Permanent URLs and Worker deployment](deployment/cloudflare/README.md#future-releases)

**Avalonia is the supported SIP Testing Tool desktop app.** The project is `src/sip-testing-tool`.

The main window's title shows the running release version, including prerelease identifiers, for example **SIP Testing Tool v3.0.0-beta.6**. The title and updater read the same application informational version; commit/build metadata is omitted from the title.

Open **`src/sip-testing-tool.sln`** in Visual Studio with .NET 10. The first project, **sip-testing-tool**, is the desktop startup project. Use **Build Solution** and **Start Debugging**. NuGet restores the dependencies. The Avalonia extension for Visual Studio is optional for XAML previewing. You can also run `dotnet build src/sip-testing-tool.sln` with the .NET 10 SDK.

For local macOS builds, see [Building from source on macOS (unsupported)](#building-from-source-on-macos-unsupported).

## Projects

| Project | Purpose |
| --- | --- |
| `src/sip-testing-tool` | Avalonia desktop app with updates for portable Windows EXEs and Linux AppImages on x64 and ARM64. |
| `src/sip-core` | Shared SIP client used by the desktop app and console. |
| `src/sip-console` | [SIP Console](src/sip-console/README.md) runs JSON command sequences for scripted testing and PRTG monitoring. |
| `src/sip-mock-server` | [Standalone SIP2 mock server](src/sip-mock-server/README.md) with Standard and Polaris profiles, fictional records generated on demand, and optional strict authentication. |
| `tests/sip-tests` | Cross-platform protocol, field inspection and console regression checks (`net10.0`). |
| `tests/sip-desktop-tests` | Portable Avalonia, SIP session, settings and updater regression checks. |
| `tests/sip-mock-server-tests` | Loopback SIP2, circulation, Polaris inspection and console integration checks. |

The app keeps connection, login, patron and item values in the top ribbon. Select a command in the left workbench and use **Execute**; the colored, selectable raw sent/received log remains on the right. The split between workbench and log is resizable. Notice update fields are inline in the workbench.

In the desktop app, press **Enter** in any connection field to **Connect**, or in any login field (including the algorithm options) to **Login**. Enter focuses the corresponding button, so the next **Tab** moves directly to the next section: Login after Connect, or Patron after Login. Validation errors focus the field needing correction. Login becomes available after connecting. When the vendor profile list is open, Enter accepts the highlighted choice; press Enter again to log in. The profile list includes the documented Polaris values **SIP**, **ENVISIONWARE**, **COMPRISE**, **3M** and **ITG**. **SIP** selects the default profile; clearing the field omits VP. Custom profile values can still be typed.

Default connection fields start blank, including the port. **Connect** requires a server and a numeric port from 1 through 65535. Editing the ribbon, importing a `.sipc` file or reloading defaults closes the old connection when the selected host or port changes. Select **Connect** before using **Login** or **Execute** again. Reapplying the same host and port or editing other fields keeps the connection open. Saving defaults keeps the current ribbon values, command options, connection and message history. Use **Settings → Reload default values** to apply the saved fields to the ribbon.

If defaults fail to load, theme changes apply in memory and restarting for an update also preserves the settings file. To resume saving preferences, repair the file and reload it, or choose **Settings → Change default settings → Save defaults** to replace it explicitly.

In the desktop message log, hover over either character of a field identifier such as **AO**, **AA**, or **U4** to see its name and description. Help covers sent and received SIP2 fields, the **AY** sequence number and **AZ** checksum, and vendor extensions. Alphanumeric identifiers are recognized without treating their values as malformed data. Unknown field codes retain their original values and are labeled as possible server-specific extensions. Standard descriptions follow the [SIP2 protocol definition](https://developers.exlibrisgroup.com/wp-content/uploads/2020/01/3M-Standard-Interchange-Protocol-Version-2.00.pdf). The live transcript stays raw and can be selected or copied.

Hover over a fixed field value to see its name, decoded value and exact character range within the message. This includes message IDs, date/time values, policy/status flags, language and payment codes, patron status/summary flags, item counts, fixed-length optional fields, and the **AY**/**AZ** values. A subtle dotted outline marks the whole field, including blank spaces and wrapped rows; identified fixed fields include their code in the outline. Click a fixed field to keep a solid outline after moving the pointer away; click elsewhere, select text, or press **Escape** to clear it. Outlines follow scrolling, resizing and themes without changing the raw transcript or its formatting. Unknown message headers and incomplete fixed values are left uninterpreted; identifier help is still available at recognized variable-field boundaries.

Patron status, summary and supported-message (**BX**) flags can be inspected individually, including blank flags. Each tooltip names the hovered flag, shows its position and set/not-set state, and includes a checklist of the whole group. While inspecting a group, faint cell borders separate its positions and an underline marks each set flag; the hovered or clicked flag has its own outline. Reserved positions and unexpected values are labeled explicitly. Patron status and summary use a space for not set; BX uses **N**. These visual guides leave the transcript text unchanged.

Click **+** beside a log message in the app to open its field table beneath the transcript. Each field has a name, brief description and value in message order, including repeated fields and the sequence/checksum trailer. Patron status, summary and supported-message fields have a parent row followed by an indented row for every flag, with explicit **SET**, **Not set**, reserved or invalid states. Unknown fields and incomplete data retain their original values. The table shows one message at a time; another **+** switches messages. Drag the divider to resize the table, click **−** or **Collapse** to close it, or press **Escape** while the table has focus. Table cells can be selected and copied.

In Avalonia, **Actions → Focus messages** jumps to open properties or the first visible message expander; an empty log focuses **Clear log**. **Tab** and **Shift+Tab** reach the visible message expanders and skip the read-only transcript. The transcript still supports mouse selection, copying and inspecting the message at its caret. Press **Enter** or **Space** to toggle a focused expander. Expanding a message immediately focuses its properties. Use the arrow keys to browse property rows; **Escape** closes the properties and returns focus to an expander. Clearing the log returns focus to **Clear log** when the focused message disappears. See the [keyboard shortcuts](#desktop-keyboard-shortcuts) below.

Polaris field help uses the supplied **SIP Message Documentation** (July 2010, pages 2–4), **RPA via SIP for Vendors 2012**, and **Polaris SIP2 Custom Extensions & Enhancements** (revised 23 October 2026) references. The last document is an unofficial static analysis of SIPService.exe **8.1.7065.1**. The reference names birth/expiration dates, patron codes and home branches, statistical classes, postal codes, and checkin collection/call-number/hold fields. **U1–U5** are library-defined **User1–User5** attributes, identified together in the 8.1 reference; their configured text is preserved. Checkin **CV** alert codes remain distinct from the historical Polaris 3.6 login field; the 8.1 reference does not establish CV as a login alias. Login **CP** authentication overrides and the patron username/barcode behavior of **AA** are explained in their message context.

The 8.1 additions identify **FA** as accrued fines total, **PC** and EnvisionWare **SI** as internal patron IDs, **PB** as the resolved patron barcode, and **DB** as patron credit balance. Numeric text is preserved: FA's observed integer truncation is explained, and DB/FA monetary units remain unconfirmed. The **PY** help describes the local end-of-day expiration comparison and warns that an unevaluated/default N does not establish that registration is current. Known response headers **42** (deposit-account activity) and **44** (notice update) expose their first tagged fields correctly. In response 42, **TX** is documented only as literal zero in the analyzed build. Notice-pair **BK** is an echoed request value with an unconfirmed business meaning. These definitions do not assume the unproven request-41 layout or response-44 result-code mappings.

Recognized Polaris **AV** fine entries expand into child rows for the fine transaction ID and outstanding amount, plus fine type, fee description, related item barcode and title where supplied. The documented amount-first 3M format keeps the combined fee description/title together because it specifies no boundary between them. Layouts are recognized from the value syntax; the two references differ on some vendor-profile mappings. Unknown layouts and extra data remain readable without guessed components. Hovering an AV identifier also lists its decoded components. Count rows and simple name/address fields omit descriptions that merely repeat their names; counts still distinguish numeric values from unavailable blank counts.

The [worked field dictionary sample](examples/field-definitions.example.json) contains **96 entries covering 85 field codes and 55 value labels**, generated from the current compiled field reference. It includes the standard tagged fields, library-defined U1–U5 labels, Polaris extensions and message-specific meanings. This is a reference/template for the proposed optional dictionary; external-file loading has not yet been implemented. The opinionated defaults and parsing rules remain compiled into the application.

In the sample, `version` identifies the JSON format. Each `fields` entry has a `code`, `name` and `description`; optional `messages` scopes it to the listed two-digit message IDs, and optional `values` maps exact raw strings to explanations. A general entry and a message-specific entry can share a code; the scoped entry takes precedence in that message. Quoted numeric keys preserve leading zeroes, and the two-space CV key represents a blank checkin alert. Keep only the entries/properties you intend to customize in a future override file so omitted definitions inherit the compiled defaults. Fixed message headers, flag positions, date decoding and compound AV parsing continue to use their built-in implementations.

**Checkout** includes renewal policy, no-block mode, an optional no-block due date/time, item properties (CH), terminal password (AC), fee acknowledgement (BO), and cancel (BI). Check the date picker to include its date/time; an unchecked picker sends a blank date. Blank item properties omit CH. BO and BI each offer **Omit field**, **No (N)** and **Yes (Y)**. The AC terminal password is separate from the shared login password (CO) and patron PIN (AD).

**Tab** and **Shift+Tab** select the entire existing textbox value on every visit, ready to overwrite; mouse clicks still place the caret normally. This applies to the ribbon, command options and dialog textboxes. Dark mode uses muted textbox borders and a subdued focus outline.

Checkout defaults preserve the previous request: renewals allowed, no-block off, blank due date, empty AC, no CH or BI, and BO=N. Values stay in place while switching commands. **Reset checkout options** restores those defaults without changing the shared values or message history.

## Desktop keyboard shortcuts

These shortcuts apply to the Avalonia app. Application letter shortcuts use **Ctrl** on Windows/Linux and **Cmd** on macOS, where **Cmd** means Command (⌘). Function keys handle execution and navigation. Shift combines with the shortcuts shown below. Message inspection uses **Ctrl+Enter** on Windows/Linux and **Cmd+Enter** on macOS. Standard Copy, Cut, Paste, Select all and Undo shortcuts remain available.

| Action | Windows / Linux | macOS |
| --- | --- | --- |
| Execute the selected SIP command | F5 | F5 |
| Connect / reconnect | Ctrl+N | Cmd+N |
| Execute SIP Login | Ctrl+U | Cmd+U |
| Focus the command dropdown | Ctrl+K | Cmd+K |
| Focus and select server address | Ctrl+L | Cmd+L |
| Focus and select patron barcode (AA) | Ctrl+P | Cmd+P |
| Focus and select item barcode (AB) | Ctrl+I | Cmd+I |
| Show / hide the focused password or PIN | Ctrl+Shift+H | Cmd+Shift+H |
| Focus messages | Ctrl+J | Cmd+J |
| Next application panel | F6 | F6 |
| Previous application panel | Shift+F6 | Shift+F6 |
| Find in message log | Ctrl+F | Cmd+F |
| Find next occurrence (active search) | Ctrl+G or F3 | Cmd+G or F3 |
| Find previous occurrence (active search) | Ctrl+Shift+G or Shift+F3 | Cmd+Shift+G or Shift+F3 |
| Close search (search input or transcript focused) | Escape | Escape |
| Export the message log | Ctrl+S | Cmd+S |
| Clear the message log | Ctrl+Shift+X | Cmd+Shift+X |
| Reset selected command options | Ctrl+R | Cmd+R |
| Toggle dark mode | Ctrl+D | Cmd+D |
| Inspect the message at the raw-log caret | Ctrl+Enter | Cmd+Enter |

Discover the complete action list and shortcuts in **Actions**, with dark mode under **View**. Contextual hints appear on the Execute button, beside the command dropdown and beside the message-log heading; control and field-label tooltips also show shortcuts. Menus, buttons and shortcuts share their action implementations and availability rules. Shortcuts leave modal dialogs and native file pickers in control.

Dedicated field-focus shortcuts select the current value for replacement. For repeated tests, focus a barcode, enter it, press **F5**, inspect the response and repeat. Execution uses the selected command's existing validation and runs only while connected and idle. **Login** always sends SIP Login without changing the selected command; Connect/reconnect uses the Connect button's validated, cancellable workflow. Holding an execution, connection, login, destructive, export or theme key does not repeat the action.

SIP Password, Patron PIN, their default settings, and Terminal password (AC) start masked. Use the built-in eye button (shown for nonempty fields) or **Ctrl/Cmd+Shift+H** to show or hide the focused field. Leaving the field hides it again; moving between the input and its eye stays within the field. Reopening settings or rebuilding command options starts masked. Password inputs describe the shortcut, and the eye exposes its checked state. Visual reveal preserves the bound value and keeps the automation value masked.

**F6** and **Shift+F6** cycle forward and backward through Connection, Login, Patron, Item, Command / Options and Messages, wrapping and skipping unavailable panels. Panel navigation preserves field values and selections, keeps normal Tab navigation, and returns to an expanded inspector when navigating to Messages.

**Find** in the message-log header or **Actions → Find in message log** opens AvaloniaEdit's search within the read-only transcript and focuses its input. Reopening selects the existing term. Search highlights sent and received text, supports case-sensitive, whole-word and regular-expression matching, and wraps through results with **Ctrl/Cmd+G / Ctrl/Cmd+Shift+G** or **F3 / Shift+F3**, from either the search input or transcript. **Enter / Shift+Enter** in the search input also navigate forward/backward. Navigation is inactive when search is closed. New messages remain searchable without pulling the viewport away from an active search. Escape in search or the transcript closes search and retains the current selection; automatic scrolling resumes on the next appended transaction. Escape in the inspector retains its usual collapse behavior. Replacement is unavailable.

Clearing a nonempty log and resetting modified command options require confirmation, with **Cancel** focused by default. Empty logs and default options need no confirmation. Reset affects only the selected command, including its range, fee or notice fields, while preserving shared connection, patron and item details and other commands' options. Clearing closes stale search results and inspectors.

**Export log**, **Actions → Export message log**, and **Ctrl/Cmd+S** mask terminal passwords (`AC`), patron passwords/PINs (`AD`), and login passwords (`CO`) in sent and received messages. The export marks unrecognized messages and ambiguous fields as omitted. It checks credential tags regardless of case. An ordinary value such as `Reader` contains `ad` and is omitted because it could hide a missing separator. Modified messages omit the original checksum. Use **Actions → Export unredacted message log** and confirm to save the full transcript, which may contain reusable passwords and PINs.

## Command options

Only the selected command's options are shown. Labels sit beside their inputs when the workbench has enough room. Fields stack beneath their labels when a long caption, date value or dropdown choice needs the extra width. The rows adjust when the divider is dragged. All command options stay in the running session while switching commands or themes. Each command has a **Reset … options** button that affects that command's fields. New command options are session-only; saved defaults and `.sipc` files continue to cover the existing shared settings.

Avalonia uses compact control sizes and spacing to keep all twelve commands visible without scrolling at the minimum window size with the default workbench width. Its ribbon aligns the field rows and action buttons, and the editable vendor profile has an explicit dropdown arrow. Date/time controls share a single border around their checkbox, text and calendar button. Default settings use labels beside their values; character encoding offers UTF-8 and ISO-8859-1 plus typed encoding names. Field-table headings track the actual row width, including when a scrollbar appears; parent fields are shaded and set/invalid flag values receive emphasis. Notice choices use readable labels.

| Command | Editable options |
| --- | --- |
| Checkin | No block; return date/time; return location (AP); item properties (CH); terminal password (AC); cancel (BI). |
| Renew | Third-party renewals; no block; due date/time; include shared item barcode (AB); title identifier (AJ); item properties (CH); terminal password (AC); fee acknowledged (BO). |
| Renew all | Terminal password (AC); fee acknowledged (BO). |
| Item information | Terminal password (AC). |
| Patron information | Summary; optional BP/BQ range; language code; terminal password (AC). Ranges can be cleared to omit them, including with no summary selected. |
| Patron status | Language code; terminal password (AC). |
| End session | Terminal password (AC). |
| Fee paid | Fee/payment types; amount; currency code; fee identifier (CG); transaction ID (BK); terminal password (AC). |
| Notice update | Delivery status/date/medium; notice type; comment (DE); terminal password (AC). Uses the shared patron and item barcodes. |
| Login | User ID and password algorithm identifiers; credentials, location and vendor profile remain in the ribbon. |
| ACS Status | Self-check status; maximum print width; protocol version. |

Defaults retain the existing request choices: Checkin no-block is off and return location falls back to the shared Terminal (AP); Renew allows third-party renewal, no-block is off, and its date starts fourteen days ahead; language codes are `000`, currency is `USD`, login algorithms are `0`, and ACS status is `0` / `100` / `2.00`. Reset recomputes suggested dates. Blank optional fields are omitted as indicated by their tooltips; existing empty AC fields remain for commands that previously sent them. BO and BI distinguish omission from explicit N/Y. Checkin and Renew now honor the selected no-block flag.

An unchecked Checkin return date or Notice delivery date uses the execution time. An unchecked Checkout or Renew due date sends eighteen spaces. Selecting a calendar date preserves the entered time. SIP dates use the Gregorian calendar and local clock time. Invalid inputs produce a status-bar message before the request is sent.

For Fee Paid, enter a non-negative amount using digits and, if needed, your current region's decimal separator with digits on both sides. Grouping, signs, currency symbols and amounts that require rounding are rejected. The request uses a decimal point and preserves the entered precision. Structured fields reject the active field separator, CR, LF and NUL.

The ribbon's institution (AO) and terminal (AP) values are read for each execution, so edits after connecting take effect on subsequent requests. A Checkin return-location override takes precedence over the shared AP value.

Login algorithm identifiers describe **already encoded** values agreed with the SIP server. `0` sends plain text. Changing an identifier does not perform encryption; the tool sends the visible credentials as entered. Field mappings follow the [SIP2 protocol definition](https://developers.exlibrisgroup.com/wp-content/uploads/2020/01/3M-Standard-Interchange-Protocol-Version-2.00.pdf); Notice update retains the existing server-specific message 43 implementation. The desktop app and console use the shared SIP client. The field reference and Polaris decoding are shared in `sip-core/Inspection`, so descriptions and compound values stay consistent.

The app provides **View → Dark mode** and previews theme changes in the settings dialog; cancelling restores the original theme. Its field table uses virtualized rows, selectable cells and **Copy table** for tab-separated output. **Inspect message fields** in the raw log's context menu inspects the message at the caret. Hover and pinned outlines use a separate drawing layer so moving the pointer preserves text, selection and colors.

The Avalonia app uses cancellable asynchronous connection attempts with a **two-minute connection timeout**, including name resolution. **Cancel** appears beside Connect while an attempt is pending; cancelling or a failed attempt releases the connection controls for an immediate retry. The log and window remain usable while connecting, and errors distinguish name-resolution failures, refused connections and unreachable networks. SIP commands run one at a time and have a 30-second deadline for sending the request and receiving the complete response. The app supports the existing encoding/checksum settings, light/dark themes, Always on Top, settings import/export and log copy/export. Saved defaults live outside the installation in the current user's application-data directory: `%APPDATA%\Clc\SipTestingTool\settings.json` on Windows, normally `~/.config/Clc/SipTestingTool/settings.json` on Linux. Use **Settings → Import settings** to bring across a `.sipc` file from the retired Windows Forms app. Defaults start with automatic connection disabled and empty connection details.

**Settings → Export settings** writes an importable `.sipc` with the login password and patron PIN blank. Choose **Export settings with credentials** and confirm to transfer them. Imported settings and saved defaults treat explicit null optional text as blank. Omitted Patron Information ranges keep the suggested values `1` and `5`, while explicit null or blank ranges omit those fields from the request. Settings can carry draft values for validation when connecting or running a command.

For local destinations, both exports check permissions before writing, then flush and close a temporary sibling before publishing it. Windows temporary and new files have a protected DACL granting access only to the current user. On replacement, Windows prepares the export with the destination's DACL and metadata inside an NTFS transaction. The staged file stays invisible until commit. The transaction reserves the destination name while the app rechecks the original file and DACL. Readers that allow delete sharing see a complete old or new file. Replacement requires NTFS transaction support and rejects EFS encrypted destinations.

On Unix, temporary and published files have at most owner read/write mode bits. New destinations require hard-link support. Extended ACLs and mounted providers can affect effective access. On Linux, the app confirms overwrites using the final filename after the picker applies any extension. When a storage provider supplies only a writable stream, the app prepares the export before opening the stream. That provider controls permissions and whether replacement is atomic.

Both apps read through SIP's carriage-return terminator and limit each response to 1 MiB on the wire through that terminator. A trailing line feed already buffered or immediately available on the socket is retained for console regex matching. A line feed that arrives later is consumed before the next response. An incomplete or oversized response, network failure, or timeout closes the affected connection and discards its buffered data. Reconnect to run another command. The apps never replay commands automatically.

The console project includes `Examples/acs-status.json`. Supply a JSON filename or inline JSON. The console validates the entire script, including every command and success expression, before connecting. Each command needs a nonblank PRTG channel `Name`. Names must be unique when compared without case or surrounding whitespace. A configuration error produces a PRTG sensor error and exit code 1.

Variable fields accept case-insensitive aliases (`patronBarcode`, `itemBarcode`, `patronPin`, `itemProperties`, `feeAcknowledged`, `vendorProfile`, `locationCode`, `sipUsername`, `sipPassword`, `itemTitle`) or a raw tag matching `[A-Z][A-Z0-9]`, including vendor tags such as `U4`. Field data must be representable in the selected encoding. `FieldTerminator` defaults to `|` and can be set to a single character agreed with the server.

For Fee Paid, `FixedFields` must contain a SIP timestamp, two digits each for fee type and payment type, and a three-letter currency code, for example `{now}0102USD`. Set `BV` to a non-negative amount string with a decimal point if it has a fractional part.

Each command expands all its `{now}` placeholders to the same local SIP timestamp immediately before sending. A custom separator must be safe for every possible timestamp wherever it would terminate a field.

The console allows 10 seconds to resolve the host and establish a connection, then 15 seconds per command to send the request and receive a complete response. Set `TransactionTimeoutSeconds` in the JSON to override the per-command deadline (1 to 300 seconds).

Each nonblank `SuccessRegex` gets a 250 ms match deadline for responses up to the 1 MiB wire limit. Exceeding it sets that channel to 0 and adds a deadline message to the sensor text. Other channel results are retained, and the console exits normally, as for a nonmatch.

With `CheckChecksum` enabled (the default), the client verifies the checksum against the bytes received. Missing, malformed, or incorrect checksums make the PRTG channel fail even when the response matches `SuccessRegex`. Set `CheckChecksum` to `false` for servers without checksum validation. A transport failure produces a PRTG sensor error. The desktop log retains complete responses with checksum failures for inspection.

## Desktop publishing and updates

Select **Windows-Zip** for x64 or **Windows-ARM64-Zip** for ARM64 in Visual Studio's Publish page. The finished ZIP contains one `sip-testing-tool.exe`. Extract it to a writable folder and run it. **Windows-SingleFile** publishes the x64 EXE directly.

| Profile | Finished output | Run |
| --- | --- | --- |
| `Windows-Zip` | `artifacts/avalonia/releases/win-x64` | Extract `SIP-Testing-Tool_win-x64_v<version>.zip` and run its EXE |
| `Windows-ARM64-Zip` | `artifacts/avalonia/releases/win-arm64` | Extract `SIP-Testing-Tool_win-arm64_v<version>.zip` and run its EXE |
| `Linux-AppImage` | `artifacts/avalonia/releases/linux-x64` | `SIP-Testing-Tool_linux-x64_v<version>.AppImage` |
| `Linux-ARM64-AppImage` | `artifacts/avalonia/releases/linux-arm64` | `SIP-Testing-Tool_linux-arm64_v<version>.AppImage` |
| `Windows-SingleFile` | `artifacts/avalonia/publish/win-x64-single-file` | The EXE directly |

**Both Linux AppImages include .NET 10.** Download the AppImage for your architecture, keep it in a writable location, make it executable, and run it. Use `linux-x64` or `linux-arm64` for `<rid>`. [GitHub Releases](https://github.com/clcdpc/sip-testing-tool/releases)

```sh
chmod +x SIP-Testing-Tool_<rid>_v<version>.AppImage
./SIP-Testing-Tool_<rid>_v<version>.AppImage
```

The AppImage still requires compatible Linux desktop/system libraries, including glibc, and normal AppImage execution support. Its native launcher supports extraction mode (`APPIMAGE_EXTRACT_AND_RUN=1`) on systems without FUSE.

The Windows ZIPs require the .NET 10 Runtime for the executable's architecture. Install **Arm64** for the Windows ARM64 ZIP and **x64** for the Windows x64 ZIP. The matching Windows Desktop Runtime or SDK also satisfies this requirement. The executable includes Avalonia's native graphics and text libraries and extracts them into .NET's temporary cache on startup. [Download .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

Visual Studio's folder link opens the finished output shown above. Profile paths stay relative to the application project because Visual Studio also reads profiles as XML streams without their file location. `PublishPaths.props` supplies the repository root for internal staging. Choosing another destination in Visual Studio, or passing `-p:PublishDir=...`, sends the finished ZIP/AppImage there. Raw files for packaging stay under `artifacts/avalonia/staging/<runtime>`. Packaging requires PowerShell 7 (`pwsh`).

Linux AppImage packaging requires a Linux host that matches the target architecture, the .NET 10 SDK, PowerShell 7, Bash, GNU coreutils, `curl` and `file`. On Ubuntu, install the extra OS packages with `sudo apt-get install curl file`. Packaging checks its commands and the host architecture before staging. It caches the pinned appimagetool and AppImage runtime under `artifacts/tools/appimage/x86_64` or `artifacts/tools/appimage/aarch64`. Each reuse verifies SHA-256 and replaces invalid entries after a verified download.

Equivalent commands from the repository root:

```text
dotnet publish src/sip-testing-tool -c Release -p:PublishProfile=Windows-Zip
dotnet publish src/sip-testing-tool -c Release -p:PublishProfile=Windows-ARM64-Zip
dotnet publish src/sip-testing-tool -c Release -p:PublishProfile=Linux-AppImage
dotnet publish src/sip-testing-tool -c Release -p:PublishProfile=Linux-ARM64-AppImage
dotnet publish src/sip-testing-tool -c Release -p:PublishProfile=Windows-SingleFile
```

Run the Linux publish command on Linux. It publishes the native apphost, application resources, dependencies and complete .NET 10 runtime with single-file publishing, trimming, Native AOT and ReadyToRun disabled, then packages that output into one AppImage. Each packaging profile produces one download. Local publishing can rebuild the same version; the release workflow refuses to replace a published GitHub release.

Local builds and Visual Studio publishing default to **`0.0.0-dev`**, with optional SDK-added commit metadata. They work without Git tags or GitHub Actions variables, and do not infer a release version from local tags. Development packages keep that identity in their filenames and title and skip automatic update requests, including when packaged as an EXE or AppImage. For a deliberately versioned manual publish, append an explicit MSBuild version, for example `dotnet publish src/sip-testing-tool -c Release -p:PublishProfile=Windows-Zip -p:Version=3.0.0-beta.6`. Do not edit the project file to increment a release version. Packaging verifies the embedded application version before producing a download.

The app uses StageKit.Updatum to select compatible assets and download verified updates from published GitHub Releases. Stable builds receive stable releases only. Prerelease builds, such as `2.1.2-beta.1`, receive newer prereleases and stable releases. Installing a stable release returns the app to stable-only updates. Version selection follows semantic version precedence, so `beta.2` precedes `beta.10`, and the final `2.1.2` follows every `2.1.2` prerelease. Commit/build metadata does not affect ordering. The app checks every page of GitHub releases before selecting the highest compatible version, regardless of publication order. If a required page fails, the app reports that the check is unavailable. After a complete check, the app reports whether the installed version is current or newer eligible releases lack a compatible update. [StageKit.Updatum](https://github.com/sn4k3/StageKit/tree/v0.4.1/src/StageKit.Updatum) · [GitHub Releases](https://github.com/clcdpc/sip-testing-tool/releases) · [Semantic versioning](https://semver.org/)

**Settings → Change default settings → GitHub update repository** controls the source. Leave it empty to disable checks. Changing or clearing the saved repository cancels any in-progress check or download and discards staged updates. After changing the repository, check for updates again to download from the new source. A cancelled operation may take time to finish cleaning up. A temporary file that cannot be deleted remains ineligible for installation. Existing settings with the old default web feed migrate to this repository. Startup checks can be disabled independently, and **Updates → Check for updates** checks manually. `0.0.0-dev` builds skip update requests.

Available updates download in the background and require a verified SHA-256 digest before installation. GitHub provides this digest in its Releases API. Windows and Linux also accept matching `.sha256` sidecars from historical releases. The updater verifies the download again before installation. **Restart to update** is available when the download is ready and no SIP operation or update check is running. Preferences are saved before starting the helper. Closing normally without choosing restart discards the temporary download. [GitHub Releases asset API](https://docs.github.com/en/rest/releases/assets#get-a-release-asset)

On Windows and Linux, Updatum uses a temporary backup while replacing the existing EXE or AppImage and retaining its filename. A failed file swap restores the previous file. Updatum 0.4.1 may show its temporary Windows command window during restart.

Updates follow the running executable's architecture. An x64 executable on Windows ARM64 still receives x64 updates. ARM64 installations need a matching asset, which is absent from releases that predate ARM64 packaging.

### Historical macOS releases

Existing installations can continue to run as installed. Historical macOS packages remain available from GitHub Releases. New official releases contain Windows and Linux packages only. [Historical macOS downloads](https://github.com/clcdpc/sip-testing-tool/releases/tag/v3.0.3)

The `v3.0.3` desktop updater checks for the macOS ZIP that matches the running architecture. If a newer eligible release lacks a matching ZIP and no other newer compatible release is available, it reports “A newer release has no compatible update for this installation.” This behavior is built into the historical application. Earlier macOS packages offered manual updates through GitHub Releases.

### ClickOnce on Windows

ClickOnce uses the installed .NET 10 x64 runtime and checks for updates before starting the app. It hides the Updates menu, update settings and restart controls while preserving preferences shared with the portable app.

Publish stable ClickOnce releases from the KeyLocker-configured Windows workstation. Use Visual Studio with the .NET 10 SDK and ClickOnce Publishing components. Sign in to DigiCert KeyLocker, verify that its Windows KSP can use the signing key, and sync the Central Library Consortium certificate to the publishing user's Windows certificate store. Confirm that the certificate matches the thumbprint in `ClickOnceProfile.pubxml` and that the DigiCert timestamp service is reachable. Keep credentials and private keys in the signing environment. [Microsoft ClickOnce publishing documentation](https://learn.microsoft.com/en-us/visualstudio/deployment/clickonce-deployment-dotnet) · [DigiCert KeyLocker configuration](https://docs.digicert.com/en/digicert-keylocker/client-tools/cryptographic-libraries-and-frameworks/ksp-library.html)

1. Open the solution in Visual Studio, open **Publish** on the **sip-testing-tool** project, and select **ClickOnceProfile**.
2. In the ClickOnce settings, set **Publish version** to the next stable `MAJOR.MINOR.PATCH.0`. Advance the three-component semantic version for each release, keep **Revision** at zero, and leave **Automatically increment revision with each publish** unchecked.
3. Save the settings and click **Publish**. The profile's `ApplicationVersion` must be a concrete four-component version and controls both the deployment and application versions. For example, `3.0.1.0` displays **SIP Testing Tool v3.0.1**. GitHub Releases continue to use Git tags and support prereleases.
4. Inspect the output in `artifacts/clickonce/` before copying it to the deployment server. Compare the signed `sip-testing-tool.application` identity with a known installed release, including the name, public key token, `msil` architecture and provider URL `https://siptool.clcohio.org/sip-testing-tool.application`. Confirm the Central Library Consortium publisher signature and test the `setup.exe` prerequisite installer.

To publish the version saved in the profile from the command line, use Visual Studio's MSBuild from Developer PowerShell.

```powershell
msbuild src/sip-testing-tool/sip-testing-tool.csproj /restore /t:Publish /p:PublishProfile=ClickOnceProfile
```

For an isolated Windows verification, add `/p:PublishDir=<temp-folder>/ /p:SignManifests=false /p:BootstrapperEnabled=false` to the MSBuild command. Run `pwsh -File build/TestClickOncePublish.ps1 -PublishDirectory <temp-folder> -Version 3.0.1` to inspect the generated manifests, version and payload. Run the script without arguments to check version validation, or use `-VerifyPublishing` from Developer PowerShell with ClickOnce Publishing installed to simulate consecutive unsigned publishes and check distribution switching. Windows desktop CI runs the same unsigned suite in temporary directories.

For manual installation and upgrade tests, use a clean Windows VM and a staging URL. Publish a signed copy of the older Windows Forms release and the new Avalonia release with the same staging provider URL, signing identity, application name and `msil` architecture. First test a fresh installation of the Avalonia build. Then install the older Windows Forms build on a clean snapshot, replace the staging files with the newer deployment, and launch the installed shortcut. Confirm ClickOnce upgrades in place, the application opens with the three-component title, and no Updatum controls or status appear. Repeat from the previously installed Avalonia version if applicable. A recovery release must have a higher deployment version than the problematic release so affected clients pick it up on launch.

## Building from source on macOS (unsupported)

Official binary releases cover Windows and Linux. On macOS, you can try building all three applications from source with the [macOS .NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Install the native Arm64 SDK on Apple Silicon or the x64 SDK on Intel. The script detects the hardware even under Rosetta and checks that the selected SDK matches it.

```sh
git clone https://github.com/clcdpc/sip-testing-tool.git
cd sip-testing-tool
dotnet --list-sdks
dotnet --version
```

`dotnet --list-sdks` shows the installed SDKs. `dotnet --version` shows which SDK the CLI selected. A newer SDK can be selected even when .NET 10 is installed. Follow any existing `global.json` configuration that applies to the checkout. If .NET 10 is installed, a different SDK is selected, and no `global.json` applies, create one in the repository root with these settings.

```json
{
  "sdk": {
    "version": "10.0.100",
    "rollForward": "latestFeature",
    "allowPrerelease": false
  }
}
```

These settings allow later installed stable .NET 10 feature bands and patches while excluding .NET 11. Keep this SDK configuration local to your checkout and leave it out of commits. Confirm that `dotnet --version` reports `10.0.x` before you build.

```sh
./build-macos.sh
```

Use `./build-macos.sh all` to build all three explicitly. To build one application or see usage, run one of these commands.

```sh
./build-macos.sh desktop
./build-macos.sh console
./build-macos.sh mock-server
./build-macos.sh --help
```

Each successful build replaces the corresponding application directory under `artifacts/macos/osx-arm64/` on Apple Silicon or `artifacts/macos/osx-x64/` on Intel. If publishing fails or the executable is missing or invalid, the previous build for that application stays in place. If moving the new build into place fails, the script restores the previous build. If restoration fails, the script reports the location of the saved backup.

Each application includes the .NET runtime. Launch the desktop app directly from its executable. For example, from the repository root on Apple Silicon, run the appropriate command.

```sh
./artifacts/macos/osx-arm64/desktop/sip-testing-tool
./artifacts/macos/osx-arm64/console/sip-console --help
./artifacts/macos/osx-arm64/mock-server/sip-mock-server --help
```

To try the console against the mock server on Apple Silicon, start the server from the repository root.

```sh
./artifacts/macos/osx-arm64/mock-server/sip-mock-server
```

In a separate terminal, run the console from the repository root with the checked-in example.

```sh
./artifacts/macos/osx-arm64/console/sip-console src/sip-console/Examples/mock-standard.json
```

On Intel, substitute `osx-x64` for `osx-arm64` in both commands. See the [SIP Console usage guide](src/sip-console/README.md) and [SIP Mock Server usage guide](src/sip-mock-server/README.md) for more examples.

These are local development builds (`0.0.0-dev`). macOS is outside official CI and compatibility guarantees. Automatic binary updates are unavailable. Pull newer source and rebuild to update.

```sh
git pull --ff-only
./build-macos.sh
```

### macOS rebuild recovery

An interruption can leave a staging directory at `artifacts/macos/.publish` or an `<app>.backup` directory beside the app's output. Once the build has stopped, move any incomplete app directory aside and rename the backup to the original app name. If the replacement works, you can remove the leftover backup. Remove any leftover staging directory before retrying.

## GitHub release builds

The **SIP Testing Tool release** GitHub Actions workflow builds all three executables from a `vMAJOR.MINOR.PATCH` tag on a commit in `master`, with optional prerelease and build metadata. The workflow validates the tag and passes its version to every application using `-p:Version`. The desktop title and both `--version` commands keep the prerelease suffix and omit build metadata. Windows file and assembly versions use the numeric components with a zero revision. Ordinary local builds default to `0.0.0-dev`.

Every combined release contains exactly 12 application packages. Replace `<rid>` with the matching runtime identifier and `<version>` with the version from the tag.

| Operating system | Runtime identifiers | SIP Testing Tool | SIP Console | SIP Mock Server |
| --- | --- | --- | --- | --- |
| Windows | `win-x64`, `win-arm64` | `SIP-Testing-Tool_<rid>_v<version>.zip` | `SIP-Console_<rid>_v<version>.zip` | `SIP-Mock-Server_<rid>_v<version>.zip` |
| Linux | `linux-x64`, `linux-arm64` | `SIP-Testing-Tool_<rid>_v<version>.AppImage` | `SIP-Console_<rid>_v<version>.tar.gz` | `SIP-Mock-Server_<rid>_v<version>.tar.gz` |

The four native builds run the Avalonia, shared protocol, console, and mock server suites. Each verifies the desktop package and runs both CLI executables from their extracted archives against a local mock server before uploading artifacts. The pull request workflow builds development packages and exercises the same CLI smoke tests.

After all four native jobs succeed, a dedicated `windows-2025` x64 job downloads the unsigned Windows ZIPs and signs `sip-testing-tool.exe`, `sip-console.exe`, and `sip-mock-server.exe` for both x64 and ARM64. It verifies each executable's Authenticode signature, RFC 3161 timestamp, and configured signer after extracting it from the final ZIP. Signed x64 packages also pass startup tests. This gate applies to stable releases and prereleases. Ordinary local portable publishing and PR builds produce unsigned packages.

The publication job verifies artifact digests and package contents, then checks that all six Windows ZIP hashes match those from the signing job. `build/PublishGitHubRelease.ps1` creates or reuses a draft for the triggering tag and compares the local SHA-256 of every final archive with GitHub's digest. Only the complete, verified 12-package draft becomes public. Retries replace stale assets on the draft, and published releases are protected from replacement. Prereleases are excluded from **Latest**. Only the publication job has `contents: write`, and only its publication step receives `GH_TOKEN`.

Portable desktop updates still use Updatum and the matching `SIP-Testing-Tool` package, including on historical desktop-only releases and releases with additional macOS assets. Upgrade SIP Console and SIP Mock Server manually by extracting the newer package and switching to its executable. [Desktop publishing and updates](#desktop-publishing-and-updates)

### GitHub KeyLocker setup

Configure the `code-signing` GitHub environment with the dedicated KeyLocker API key and client credentials. Under **Deployment branches and tags**, choose **Selected branches and tags** and allow the `v*` tag pattern. Confirm that the repository ruleset restricts version-tag creation to trusted actors. [GitHub environment settings](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments)

- Environment secrets are `SM_API_KEY`, `SM_CLIENT_CERT_FILE_B64`, and `SM_CLIENT_CERT_PASSWORD`. The Base64-encoded PKCS#12 file authenticates the runner to DigiCert. The publisher certificate's signing key stays in KeyLocker.
- Set `SM_HOST` to `https://clientauth.one.digicert.com` and `SM_CODE_SIGNING_CERT_SHA1_HASH` to the publisher certificate's 40-character hexadecimal thumbprint. Rotate the API key and client certificate secrets before they expire. Update the thumbprint when the publisher certificate is renewed.
- The workflow installs the reviewed Windows x64 DigiCert Software Trust Manager MSI with Windows Installer in unattended mode. It verifies the pinned SHA-256 and the embedded Authenticode signature from the reviewed DigiCert, Inc. certificate before running the MSI. It checks that `smctl.exe` and the Windows Key Storage Provider are available before the separate signing step receives credentials. The signing step synchronizes the certificate with `smctl windows certsync` and uses the x64 Windows SDK SignTool with SHA-256 for both the signature and timestamp. [DigiCert unattended MSI setup](https://docs.digicert.com/en/software-trust-manager/ci-cd-integrations-and-deployment-pipelines/scripts/gitlab/scripts-for-signing-using-ksp-library-on-gitlab.html) · [SignTool options](https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool)

The [Windows MSI pin](build/DigiCertWindowsInstaller.psd1) records version `1.70.1`, the official download URL, its SHA-256, and the reviewed publisher thumbprint. The public vendor URL uses `latest`. A change in the downloaded bytes stops setup until the pin is reviewed and updated.

To update the pin, download the Windows x64 MSI and its published SHA-256 from DigiCert. Prefer a version-specific vendor URL when available. Match `Get-FileHash -Algorithm SHA256` against the vendor digest, then use `Get-AuthenticodeSignature` to confirm a `Valid` embedded Authenticode signature from DigiCert, Inc. Read `ProductVersion` from the MSI Property table and record the version, URL, SHA-256, and signer certificate thumbprint together in a reviewed PR. Run `pwsh -File build/TestDigiCertWindowsInstaller.ps1` on Windows and verify installation on the next signed prerelease.

For missing tools, check the DigiCert setup step and the runner's Windows SDK. For certificate sync failures, check `SM_HOST`, the API key and client certificate expiry, the PKCS#12 password, and the service user's access to the keypair. If the certificate is missing after sync, confirm its current thumbprint. For signing or verification failures, check the keypair's signing permission, certificate trust, and access to `http://timestamp.digicert.com` before rerunning. A successful release requests six signatures.

### First live signing run

1. After merging the signing PR, confirm **Enable release immutability** under **Settings → General → Releases**. Update your local `master` and push a fresh prerelease tag such as `v3.1.0-rc.1`. Pushing the tag authorizes automatic publication. [GitHub release immutability](https://docs.github.com/en/code-security/how-tos/secure-your-supply-chain/establish-provenance-and-integrity/prevent-release-changes)
2. In Actions, confirm the KeyLocker certificate sync succeeded, all six executables passed signing and timestamp verification, the signed x64 smoke tests passed, and the publication job completed.
3. Confirm the release is immutable and has exactly 12 packages. Compare each download's SHA-256 with GitHub's `digest` from `gh api repos/clcdpc/sip-testing-tool/releases/tags/<tag>`. Extract each Windows ZIP and run `signtool verify /pa /all /tw /v <exe>`. Use `Get-AuthenticodeSignature -LiteralPath <exe>` to confirm `Valid` status, a timestamp certificate, and the configured signer thumbprint on all six executables.
4. On native Windows x64 and ARM64, download the matching ZIPs and start the desktop and both command-line applications. Where an earlier prerelease is installed, use **Updates → Check for updates** and **Restart to update**, then confirm the desktop title shows the new version.

### First stable combined release

Deploy and verify the production Worker from PR #33 while the previous stable release is still current. Check all available Windows and Linux desktop downloads, HTTP 410 for all six retired macOS routes, and HTTP 200 for both ClickOnce URLs. The console and mock server packages may be unavailable on historical desktop-only releases. [Worker rollout](deployment/cloudflare/README.md#first-combined-release)

After [the first live signing run](#first-live-signing-run) and Worker verification succeed, tag the merged commit with a fresh stable version. **Pushing the tag authorizes automatic publication.** The example version below is illustrative.

```text
git tag -a v3.1.0 -m "Release 3.1.0"
git push origin v3.1.0
```

Confirm GitHub publishes exactly 12 application packages, then allow up to 10 minutes for the Worker metadata cache to refresh. From `deployment/cloudflare`, run `pwsh -File ./Deploy.ps1 -VerifyOnly -RequireArm64`. Manually confirm all 12 redirects point to their exact assets for the tag you pushed. Recheck the six retired macOS routes and both ClickOnce URLs.

For a two-version beta update test on Windows or Linux, run the older prerelease for your architecture and choose **Updates → Check for updates**, then **Restart to update**. Confirm the restarted title shows the newer version.

### Local command-line packages

Use the .NET 10 SDK and PowerShell 7.4 or later. Choose a runtime identifier from the table and run either publish command from the repository root. The packages are written to `artifacts/cli/releases/<rid>`.

```powershell
$rid = 'win-x64' # Use your native runtime identifier to run the smoke tests.
$version = '0.0.0-dev'
./build/PublishCommandLineRelease.ps1 -Product sip-mock-server -RuntimeIdentifier $rid -Version $version
./build/PublishCommandLineRelease.ps1 -Product sip-console -RuntimeIdentifier $rid -Version $version
./build/TestCommandLineRelease.ps1 -Directory "artifacts/cli/releases/$rid" -RuntimeIdentifier $rid -Version $version
```

For screenshot testing, extract the mock server ZIP or `tar -xzf` archive into a fresh folder, then run `./sip-mock-server` (`.\sip-mock-server.exe` on Windows). Import `examples/standard.sipc` or `examples/polaris.sipc` into the desktop app and follow the screenshot walkthrough. For console testing, extract its archive separately and run `./sip-console Examples/mock-standard.json` (`.\sip-console.exe` on Windows) while the mock server listens on its default ports. [Mock server quick start](src/sip-mock-server/README.md) · [Console quick start](src/sip-console/README.md)

Both packages include the .NET runtime in one executable. .NET loads managed assemblies from the bundle and extracts native libraries where needed. The launching account needs a writable per-user cache, normally `%TEMP%\.net` on Windows or `$HOME/.net` on Unix. For a restricted account, set `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to a writable directory reserved for that account. Minimal Linux installations may need system libraries such as ICU and OpenSSL. [Single-file deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/) · [Linux system dependencies](https://learn.microsoft.com/en-us/dotnet/core/install/linux-ubuntu-decision#dependencies)

To package an existing local publish, run the packager against its output directory.

```powershell
$product = 'sip-console' # Or sip-mock-server.
$publish = "artifacts/cli/publish/$product/$rid" # Use a fresh publish directory.
dotnet publish "src/$product" -c Release -r $rid -p:SipCommandLinePackage=true -p:DebugType=embedded -p:Version=$version -o $publish
./build/PackageCommandLineRelease.ps1 -Product $product -RuntimeIdentifier $rid -Version $version -PublishDirectory $publish -OutputDirectory "artifacts/cli/releases/$rid"
```

## Verification

The test projects use MSTest.Sdk 4.5.1. Open `src/sip-testing-tool.sln`, build the solution, then use **Test > Test Explorer > Run All**. Avalonia UI tests use its headless dispatcher. The shared protocol, console and mock-server tests target `net10.0` and run in CI on Windows and Linux. Tests that share dispatcher, Console or culture state run sequentially.

From the repository root, restore, build and test the solution with the .NET 10 SDK.

```text
dotnet restore src/sip-testing-tool.sln
dotnet build src/sip-testing-tool.sln --configuration Release --no-restore
dotnet test src/sip-testing-tool.sln --configuration Release --no-build --no-restore
```

Run `dotnet msbuild build/VerifyPublishPaths.proj` to check desktop publish profiles and architecture-specific staging, including how Visual Studio resolves destinations when it reads the profile as an XML stream.

Run `pwsh -File build/TestReleaseVersion.ps1` with the .NET 10 SDK to check release versioning, ClickOnce version validation, workflow permissions and package validation. On Linux, install `squashfs-tools` to build and inspect the local AppImage fixtures. The suite covers the packaging prerequisite and cache tests and the offline GitHub digest and publication tests. You can also run the offline publication tests directly with `pwsh -File build/TestGitHubRelease.ps1`.

For local static verification, run `pwsh -File build/VerifyDesktopRelease.ps1 -Directory <package-directory> -RuntimeIdentifier <rid> -Version <expected-version>`. Install `squashfs-tools` to inspect the AppImage payload on Linux. Use `-ApplicationPath <application.dll>` in place of the package directory and runtime identifier to check an unbundled build's version. To exercise Linux startup with the bundled runtime, run `xvfb-run --auto-servernum bash build/TestAppImage.sh <file>.AppImage` with Xvfb, xauth and the normal Linux desktop libraries installed.

The pull-request workflow uses `build/TestWindowsZip.ps1` to open the packaged Windows ARM64 app. `build/TestPortableUpdate.ps1` builds two native test packages using the selected profile, serves release metadata and a SHA-256 digest from a local fixture, and checks that **Restart to update** replaces the installed file and opens the replacement window. Run it with `-RuntimeIdentifier win-arm64 -PublishProfile Windows-ARM64-Zip`, or use `xvfb-run --auto-servernum pwsh -File build/TestPortableUpdate.ps1 -RuntimeIdentifier linux-arm64 -PublishProfile Linux-ARM64-AppImage` on ARM64 Linux.

Tests cover checksums, encoding, TCP connections, command serialization/options, field parsing, console output, and Avalonia workbench, accessibility, keyboard, settings/import, updates and sessions. Core-only assertions remain in `sip-tests`; retired UI tests and fixtures have been removed, intentionally reducing the test count. Both projects use MSTest assertions directly.

The tests use loopback SIP servers and Avalonia's headless platform; they never contact a production SIP endpoint.

The **Desktop tests** pull-request workflow runs the Avalonia, shared protocol/console and SIP2 mock-server suites on Windows and Linux. Shortcut tests send headless keystrokes, capture SIP requests, check focus and selection, exercise export through its storage provider, and verify theme persistence and modal safety. The gesture factory also tests Control and Command deterministically on every platform. Run `dotnet test tests/sip-desktop-tests/sip-desktop-tests.csproj --configuration Release` locally for the desktop suite or `dotnet test tests/sip-tests/sip-tests.csproj --configuration Release` for shared protocol and console checks.

Avalonia layout checks in `DesktopParityTests.Layout.cs` render every command in both themes at default and minimum window sizes, check for unnecessary scrolling and clipped choices, and verify ribbon, date-editor, settings and field-table alignment. Their PNG previews are saved under `artifacts/layout-comparison/avalonia`. They share the existing parity test class's UI session because AvaloniaEdit key bindings retain dispatcher ownership.

Accessibility checks in `DesktopParityTests.Accessibility.cs` and `DesktopParityTests.Accessibility.Inputs.cs` inspect real control automation peers, including focused settings and command inputs, nested autocomplete editors, date controls and the search toolbar. They cover all twelve command selections in both directions with open/closed dropdowns, one value-change event per selection, mouse selection, dynamically rebuilt choices, password masking and reveal, focus transitions, template recreation, labels, toggle providers, field descriptions, splitter keyboard resizing, repeated validation errors and dismissal, and settings cancellation with theme and focus restoration. Run just these checks with `dotnet test tests/sip-desktop-tests/sip-desktop-tests.csproj --filter FullyQualifiedName~Accessibility`. Headless automation metadata and event checks do not establish what a screen reader speaks.

The pinned Avalonia 12.1.4 Linux AT-SPI bridge has two remaining limitations: it does not translate `LiveSetting` into live-region/announcement events, and it exposes raw structural peers without applying `AccessibilityView` filtering. Its [peer change handler and child enumeration](https://github.com/AvaloniaUI/Avalonia/blob/2d79ba55fae1b1e71c69f93a668080c9029e6a31/src/Avalonia.FreeDesktop.AtSpi/AtSpiNode.cs) also fall back to class names for unnamed peers. Consequently, automatic error speech and suppression of names such as `VisualLayerManager`, `ContentPresenter`, `Grid`, `OptionalFieldRow` and decorative `Path` still require Linux/Orca verification and upstream bridge support. Application layout/decorations are marked `Raw` where appropriate without removing their descendants. Errors use assertive banner metadata and set the focused field's `HelpText` before focus, with explicit description-change events; the bridge [maps that description](https://github.com/AvaloniaUI/Avalonia/blob/2d79ba55fae1b1e71c69f93a668080c9029e6a31/src/Avalonia.FreeDesktop.AtSpi/Handlers/AtSpiAccessibleHandler.cs), but immediate or repeated spoken announcements cannot be guaranteed by these APIs.

Password inputs expose a `password` localized control type, a masked value, and `Password shown/hidden` or `PIN shown/hidden` through ItemStatus changes and their descriptions. Avalonia 12.1.4's [Win32 property mapping](https://github.com/AvaloniaUI/Avalonia/blob/2d79ba55fae1b1e71c69f93a668080c9029e6a31/src/Windows/Avalonia.Win32.Automation/AutomationNode.cs) does not expose UIA IsPassword, and the Linux bridge does not map ItemStatus. NVDA can therefore report an ordinary edit role; the application cannot supply the missing native protected-edit flag through the pinned public peer APIs. The named eye retains its normal toggle provider for querying visibility and Fluent's non-focusable default. It works with the pointer; Ctrl/Cmd+Shift+H operates from the focused password editor without an additional Tab stop. No plaintext secret is supplied through automation values or change events, including during visual reveal.

The same pinned Windows bridge omits ValuePattern value-change forwarding, even though the ComboBox peer exposes a value provider. Application dropdowns emit the missing peer event, which the Linux/macOS bridges map. On Windows, one shared invisible live region, declared in each window before it opens, supplies the fallback for a focused, collapsed dropdown; expanded navigation uses list-item focus without an additional live announcement. Password reveal uses that region while its editor has focus because NVDA does not announce edit-control ItemStatus changes. The region is hidden on other platforms, and the combo's accessible name stays fixed. This follows Avalonia's [documented live-region pattern](https://docs.avaloniaui.net/docs/app-development/accessibility#livesetting). The fallback can be removed when upgrading to a bridge that forwards the normal value notifications; native testing must check speech and duplicates separately from the peer events.

Connection, command-option and settings validation reuse that same Windows live region when the invalid editor already has focus, including identical repeated errors and changed messages. Connection validation remembers focus before busy-state bindings briefly disable the editor. When validation moves to a different editor, its HelpText supplies the error on focus without an extra live-region announcement. The visual banners, invalid-field focus and description cleanup remain in place.

The search customization retains the installed AvaloniaEdit 12.0.0 template and engine. Its unnamed toggles use their localized tooltip labels; icon graphics are decorative. Search buttons target the panel through the existing public routed commands because the installed [ICommand adapter](https://github.com/AvaloniaUI/AvaloniaEdit/blob/86fdebec4cff7affb0e14c7885df71d28edce777/src/AvaloniaEdit/RoutedCommand.cs) uses a static focus target and has no `CanExecuteChanged` implementation, which can otherwise leave buttons disabled when search opens from another field.

For a native screen-reader smoke test, start Orca 48.1 in a Linux desktop session, then run `dotnet run --project src/sip-testing-tool --configuration Release`. Repeat with NVDA on Windows when available. Record the OS, screen-reader version and actual speech for each check:

1. Focus **SIP Command** with Ctrl/Cmd+K. Navigate all twelve commands with Up/Down while collapsed, then repeat with the list expanded and commit with Enter. Each committed selection must be spoken once, without changing the control name or losing focus. Repeat with Summary, Self-check status, Delivery status/medium, Notice type and generated Yes/No/Omit choices; also select with the mouse. Check concise shortcut descriptions, the specific **Find in message log** button name, and the Self-check description. Focus **Resize command and message panels** and confirm Left/Right resize the panels.
2. Open **Settings > Change default settings**. Tab through all twelve text inputs, including Server and Port, and Character encoding. Confirm the focused inputs have their visible names. Open encoding suggestions with F4, select with Down/Enter, and check the editor name both with and without the list open. With disposable test values, check masked SIP Password, Patron PIN, Terminal password (AC), and both default password/PIN inputs. Test the eye and Ctrl/Cmd+Shift+H twice; record native password identification, visibility-state speech and any duplicates. The secret must not be read when toggling. Leave/return, reopen settings, and change commands; fields must start masked.
3. Change a default and preview the other theme. Escape in a normal field must cancel, restore the theme and return focus to Settings. With encoding suggestions open, the first Escape must close only the list; a second Escape must cancel. Reopen settings to confirm the edits were discarded.
4. On the main window, check Vendor profile's editor and suggestions. Select Fee paid, Notice update and Patron information; Tab through every field and confirm useful names and checkbox/toggle states. Check the date editor, inclusion checkbox and calendar button; F4 must still open the calendar.
5. Leave Server blank and press Ctrl+N twice. Record whether "Server is required." is spoken each time and whether focus returns to Server. Inspect its error description if speech is missing. Correct Server, enter an invalid Port and repeat; edit or dismiss the error and confirm stale descriptions are gone. Invalid Character encoding and GitHub update repository values must similarly identify their settings editors when saving.
6. Use an existing message log or a disposable local SIP test session, then press Ctrl+F. Enter a term and Tab through Match case, Match whole words, Use regular expressions, Previous match, Next match and Close search. Each action needs one useful name; toggles must announce their state once. Confirm Enter/Shift+Enter and F3/Shift+F3 navigation, and Escape returning focus to the log. Expand message details, focus **Resize message log and details**, and confirm Up/Down adjust both panel heights while keeping focus on the splitter.
7. Listen for duplicate labels and internal layout/icon names throughout. Record residual structural announcements and missing live error speech separately from incorrect application names; the current bridge limitations above may still be observable. Verify equivalent names, states, navigation and focus on Windows before treating Linux-only changes as cross-platform verified.

Generated output is ignored by Git. The original Git history is preserved. This consolidated version combines the .NET 10 app with ACS Status, Always On Top, configurable encoding/checksum validation, and connection-loss handling from the older project.

## Code style

Prefer straightforward control flow, descriptive names, and small methods with one purpose. Keep simple calls and expressions together; wrap at natural boundaries when it helps the reader, without enforcing a hard line length. The root `.editorconfig` supplies the shared C# formatting rules used by Visual Studio. Use braces for conditional statements.

To apply or check formatting from the repository root:

```text
dotnet format whitespace src/sip-testing-tool.sln
dotnet format whitespace src/sip-testing-tool.sln --verify-no-changes
```
