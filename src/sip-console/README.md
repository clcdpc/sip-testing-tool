# SIP Console

SIP Console runs scripted SIP2 commands and emits PRTG XML. The releases ship with .NET 10 for the chosen OS and CPU architecture. Extract the ZIP or tar.gz into a folder and open a terminal there.

```sh
./sip-console --help
./sip-console --version
./sip-console Examples/mock-standard.json
```

On Windows PowerShell, run `.\sip-console.exe` in place of `./sip-console`. The example expects the [SIP Mock Server](https://github.com/clcdpc/sip-testing-tool/blob/master/src/sip-mock-server/README.md) running with its default Standard endpoint on `127.0.0.1:6001`. It logs in and checks ACS status, the seeded patron, and the seeded item. [acs-status.json](Examples/acs-status.json) checks ACS status alone on the example loopback port `5002`.

On macOS, Gatekeeper may block the first launch of a browser-downloaded executable because these builds ship without Developer ID signing or Apple notarization. Try `./sip-console --version` in Terminal from the extracted folder. If Gatekeeper blocks the executable and you trust the download, choose **Open Anyway** for that file in **System Settings → Privacy & Security**, confirm if prompted, and rerun the command in Terminal. [Repository macOS guidance](https://github.com/clcdpc/sip-testing-tool/blob/master/README.md#local-command-line-packages) · [Apple first-launch instructions](https://support.apple.com/en-us/102445)

Give the executable a JSON file path or one quoted inline JSON argument. `Host`, `Port`, and `Commands` describe the connection and sequence. `EncodingName` defaults to `UTF-8`, `CheckChecksum` to `true`, and `TransactionTimeoutSeconds` to `15`. Commands use `Sequence` to order requests, a unique `Name` for the channel, and a two-digit `Method`. Use `FixedFields` for the SIP header, `VariableFields` for tagged fields, and `SuccessRegex` to match the reply. `{now}` inserts the current SIP timestamp. Match the server's delimiter with `FieldTerminator` when it differs from `|`.

| Invocation or result | Exit code | Standard output |
| --- | --- | --- |
| `--help` or `-h` | `0` | Usage |
| `--version` | `0` | Version with any prerelease suffix |
| No arguments | `2` | Usage |
| Completed sequence | `0` | One `<prtg>` XML document. Each command channel reports `1` for success or `0` for failure, with sensor text for failed commands. |
| Invalid input or fatal connection/transport error | `1` | A `<prtg>` document with `<error>1</error>` and diagnostic text. |

## PRTG EXE/Script Advanced sensors

1. Download the SIP Console Windows ZIP that matches the probe's architecture. Extract it and copy `sip-console.exe` to `Custom Sensors\EXEXML` under the PRTG program installation directory on the probe machine. For a cluster probe, copy the executable to this subdirectory on every cluster node.
2. Create an **EXE/Script Advanced** sensor and select `sip-console.exe` in **EXE/Script**. [Paessler EXE/Script Advanced sensor manual](https://manuals.paessler.com/exe_script_advanced_sensor.htm)
3. In **Parameters**, enter the absolute path to the JSON configuration file in double quotes. Store files containing credentials where only the sensor's Windows account and authorized users can read them. In a cluster, make the configured path available on each applicable node. Avoid inline credentials in sensor arguments or shell history.

### Upgrade an existing PRTG sensor

Pause the affected sensors and extract the matching newer Windows package. Replace the executable in `Custom Sensors\EXEXML` under the filename the sensor already uses, including on each applicable cluster node. PRTG fixes the executable selection when the sensor is created.

Run the installed executable with `--version`. Then run a representative sequence with the configured JSON as the sensor's Windows account and confirm the expected PRTG XML and channel values before resuming normal monitoring.

## Upgrade a standalone installation

Extract the matching newer release into a fresh folder and keep your command JSON. Verify `--version` and run a representative sequence before pointing your scripts to the new executable.

The toolkit source is available from [GitHub Releases](https://github.com/clcdpc/sip-testing-tool/releases). This archive includes the toolkit license and notices for the bundled .NET runtime and Newtonsoft.Json.
