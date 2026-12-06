# GitHub token health sensor

Use a Windows PRTG probe with Windows PowerShell 5.1 or PowerShell 7. The sensor calls GitHub's `/user` endpoint, which accepts fine-grained tokens without additional permissions. [GitHub endpoint permissions](https://docs.github.com/en/rest/users/users#get-the-authenticated-user)

## Provision the credential on the probe

1. Choose the Windows account that will run the sensor. For a dedicated account, configure **Credentials for Windows Systems** on the sensor's parent device and select **Use Windows credentials of parent device** under the sensor's **Security Context**. If you use the probe service context, use the actual service account for the following steps. [PRTG security context](https://manuals.paessler.com/exe_script_advanced_sensor.htm)
2. From an elevated PowerShell session on that probe, create a directory outside the repository and restrict access to the sensor account, local Administrators, and SYSTEM. Substitute the sensor account in this example.

   ```powershell
   $account = 'CONTOSO\prtg-token-sensor'
   $folder = 'C:\ProgramData\PRTG-Secrets'
   New-Item -ItemType Directory -Path $folder -ErrorAction Stop | Out-Null
   icacls.exe $folder /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' "${account}:(OI)(CI)M"
   if ($LASTEXITCODE -ne 0) { throw 'Could not restrict the credential directory.' }
   ```

3. Open a PowerShell session as the sensor account on the same probe with its Windows profile loaded. Paste the GitHub token at the masked prompt. Windows DPAPI binds the exported credential to that user and machine. [Microsoft PowerShell credential export](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.utility/export-clixml#example-3-encrypt-an-exported-credential-object)

   ```powershell
   $path = 'C:\ProgramData\PRTG-Secrets\github-token.credential'
   [pscredential]::new('GitHub', (Read-Host 'GitHub token' -AsSecureString)) |
       Export-Clixml -LiteralPath $path -ErrorAction Stop
   ```

## Install the sensor

1. Copy `GitHubTokenHealth.ps1` to `Custom Sensors\EXEXML` under the PRTG installation directory on the probe. Add an **EXE/Script Advanced** sensor and select the script. [PRTG sensor installation](https://manuals.paessler.com/exe_script_advanced_sensor.htm)
2. Select the security context used to provision the credential. In **Parameters**, enter `-CredentialFile "C:\ProgramData\PRTG-Secrets\github-token.credential"`. For custom thresholds add `-WarningDays 30 -ErrorDays 7`, substituting nonnegative whole days with the warning threshold greater than the error threshold.
3. Set a daily scanning interval and a sensor timeout of at least 30 seconds. Leave **Result Handling** set to **Discard result**. Run **Scan Now** to verify that the probe can read the credential and reach GitHub.

**Expiration Status** is `0` (Up) above 30 days remaining, `1` (Warning) from 30 days down to just above 7 days, and `2` (Down) at 7 days or fewer. Keep the channel's limits enabled with upper warning `0` and upper error `1`. Successful authentication without an expiration header is Up with an unknown expiration date. Authentication and verification failures return a sensor error. The message includes the expiration date and days remaining when GitHub reports a valid expiration date. [PRTG channel limits and JSON output](https://manuals.paessler.com/custom_sensors.htm)

For routine rotation, run `pwsh -File ./Deploy.ps1 -RotateToken` from `deployment/cloudflare` and enter the replacement when Wrangler prompts. Provision the same replacement separately on the PRTG probe by repeating the masked provisioning command under the same probe account with the same file path. Run **Scan Now** on the GitHub token health sensor. Wait at least 10 minutes after replacing the secret for the release metadata cache to expire, then verify the production downloads by running `pwsh -File ./Deploy.ps1 -VerifyOnly` from `deployment/cloudflare`. Revoke the previous token only after both checks succeed. Revoke a compromised token immediately. [Cloudflare rotation instructions](../cloudflare/README.md#rotate-the-github-token)

## Monitor the production download

Add a separate **HTTP v2** sensor for `https://siptool.clcohio.org/download/windows`. Set **Request Method** to `HEAD` and **Maximum Number of Redirects** to `0`. Run **Scan Now** and confirm the **Response Code** channel reads `302`. If the channel offers numeric limits, enable them and set both error limits to `302` so that other codes trigger an error. Verify alert behavior on your PRTG build because its default HTTP status lookup can classify redirects as Warning. [HTTP v2 settings](https://manuals.paessler.com/http_v2_sensor.htm) · [PRTG channel limits](https://manuals.paessler.com/channel_settings.htm)

After the landing page advertises the ARM64 packages, use the same HTTP v2 settings to monitor either ARM64 download separately. [Windows ARM64 download](https://siptool.clcohio.org/download/windows-arm64) · [Linux ARM64 download](https://siptool.clcohio.org/download/linux-arm64)

## Local tests

From the repository root on Windows, run `pwsh -File ./deployment/prtg/tests/GitHubTokenHealth.Tests.ps1`. The same test script runs in Windows PowerShell 5.1. It uses a temporary DPAPI file with a fake token and mocked GitHub responses.
