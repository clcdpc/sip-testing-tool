# SIP Console

SIP Console runs scripted SIP2 commands and emits PRTG XML. The releases ship with .NET 10 for the chosen OS and CPU architecture. Extract the ZIP or tar.gz into a folder and open a terminal there.

```sh
./sip-console --help
./sip-console --version
./sip-console Examples/mock-standard.json
```

On Windows PowerShell, run `.\sip-console.exe` in place of `./sip-console`. The example expects the [SIP Mock Server](https://github.com/clcdpc/sip-testing-tool/blob/master/src/sip-mock-server/README.md) running with its default Standard endpoint on `127.0.0.1:6001`. It logs in and checks ACS status, the seeded patron, and the seeded item. [acs-status.json](Examples/acs-status.json) checks ACS status alone on the example loopback port `5002`.

Give the executable a JSON file path or one quoted inline JSON argument. `Host`, `Port`, and `Commands` describe the connection and sequence. `EncodingName` defaults to `UTF-8`, `CheckChecksum` to `true`, and `TransactionTimeoutSeconds` to `15`. Commands use `Sequence` to order requests, a unique `Name` for the channel, and a two-digit `Method`. Use `FixedFields` for the SIP header, `VariableFields` for tagged fields, and `SuccessRegex` to match the reply. `{now}` inserts the current SIP timestamp. Match the server's delimiter with `FieldTerminator` when it differs from `|`.

| Invocation or result | Exit code | Standard output |
| --- | --- | --- |
| `--help` or `-h` | `0` | Usage |
| `--version` | `0` | Version with any prerelease suffix |
| No arguments | `2` | Usage |
| Completed sequence | `0` | One `<prtg>` XML document. Each command channel reports `1` for success or `0` for failure, with sensor text for failed commands. |
| Invalid input or fatal connection/transport error | `1` | A `<prtg>` document with `<error>1</error>` and diagnostic text. |

For PRTG, run `sip-console.exe` from an **EXE/Script Advanced** sensor on the Windows probe. Pass the quoted absolute path to the JSON file as the sensor argument. Run the same command as the probe account to check that the XML and file permissions are correct. Store files containing credentials where only authorized users and the probe account can read them. Avoid inline credentials in shell history or sensor arguments.

To upgrade, extract the matching newer release into a fresh folder, keep your command JSON, and point your scripts or PRTG sensor to the new executable. Verify `--version` and run a representative sequence before switching an unattended check.

The toolkit source is available from [GitHub Releases](https://github.com/clcdpc/sip-testing-tool/releases). This archive includes the toolkit license and notices for the bundled .NET runtime and Newtonsoft.Json.
