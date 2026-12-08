#Requires -Version 7.4
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$VerifyOnly,
    [switch]$RequireArm64,
    [ValidatePattern('^[a-fA-F0-9]{32}$')][string]$AccountId,
    [switch]$RotateToken
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$ProgressPreference = 'SilentlyContinue'
$site = 'https://siptool.clcohio.org'
. (Join-Path $PSScriptRoot '../../build/ReleaseVersion.ps1')

function Get-SiteResponse([string]$Path, [int]$ExpectedStatus = 0, [string]$Method = 'Head', [ref]$RetryAfter) {
    # PowerShell emits a nonterminating error alongside the first redirect response.
    $response = Invoke-WebRequest -Uri "$site$Path" -Method $Method -MaximumRedirection 0 -SkipHttpErrorCheck `
        -TimeoutSec 10 -OperationTimeoutSeconds 10 -ErrorAction SilentlyContinue -ErrorVariable responseErrors
    if (!$response -and $responseErrors) { throw $responseErrors[0] }
    if ($RetryAfter -and $response.StatusCode -ne $ExpectedStatus -and $response.StatusCode -in 429, 503 -and
        [Net.Http.Headers.RetryConditionHeaderValue]::TryParse(($response.Headers['Retry-After'] -join ', '), $RetryAfter)) {
        $retry = $RetryAfter.Value
        $when = if ($retry.Date) { "at $($retry.Date.ToString('R'))" } else { "in $($retry.Delta.TotalSeconds) seconds" }
        throw "$Path returned HTTP $($response.StatusCode) with Retry-After. Retry $when."
    }
    if ($ExpectedStatus -and $response.StatusCode -ne $ExpectedStatus) {
        throw "$Path returned HTTP $($response.StatusCode). Expected HTTP $ExpectedStatus."
    }
    return $response
}

function Test-ClickOnceOrigin {
    $null = Get-SiteResponse '/setup.exe' 200
    $null = Get-SiteResponse '/sip-testing-tool.application' 200
    Write-Host 'Verified HTTP 200 from the ClickOnce installer and deployment manifest.'
}

function Test-Production {
    Test-ClickOnceOrigin
    $stableTag = 'v(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?'
    $desktopRids = [ordered]@{
        'windows' = 'win-x64'
        'windows-arm64' = 'win-arm64'
        'linux' = 'linux-x64'
        'linux-arm64' = 'linux-arm64'
    }
    $retiredPaths = @(
        '/download/mac-arm64', '/download/mac-x64'
        '/download/console/osx-arm64', '/download/console/osx-x64'
        '/download/mock-server/osx-arm64', '/download/mock-server/osx-x64'
    )
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $retryAfter = $null
        try {
            $landing = Get-SiteResponse '/' 200 Get -RetryAfter ([ref]$retryAfter)
            $tag = if ($landing.Content -cmatch "Latest stable release <strong>($stableTag)</strong>") { $Matches[1] }
            $failure = if (!$tag) { 'The landing page has no stable release version.' }
            $platforms = @($desktopRids.Keys | Where-Object {
                $_ -cnotin 'windows-arm64', 'linux-arm64' -or
                $landing.Content.Contains("class=`"download`" href=`"/download/$_`"")
            })
            if ($RequireArm64 -and $platforms.Count -ne $desktopRids.Count) {
                $failure = 'The landing page does not advertise both ARM64 downloads.'
            }
            foreach ($platform in $platforms) {
                $path = "/download/$platform"
                if (!$landing.Content.Contains("class=`"download`" href=`"$path`"")) {
                    $failure = "The landing page is missing the $path link."
                }
                $download = Get-SiteResponse $path -RetryAfter ([ref]$retryAfter)
                $asset = Get-ReleaseAssetName -Product sip-testing-tool -RuntimeIdentifier $desktopRids[$platform] -Tag $tag
                $expected = "https://github.com/clcdpc/sip-testing-tool/releases/download/$tag/$asset"
                if ($download.StatusCode -ne 302) {
                    $failure = "$path returned HTTP $($download.StatusCode). Expected HTTP 302."
                } elseif ($tag -and (($download.Headers['Location'] -join ', ') -replace '%2b', '+') -cne $expected) {
                    $failure = "$path did not redirect to $asset in GitHub release $tag."
                }
            }
            if ($failure) { throw $failure }

            $redirects = $platforms.Count
            $unavailable = 0
            $products = [ordered]@{ 'console' = 'sip-console'; 'mock-server' = 'sip-mock-server' }
            foreach ($product in $products.Keys) {
                if (!$landing.Content.Contains("<h2 id=`"$product`">")) { throw "The landing page is missing the $product section." }
                foreach ($rid in $DesktopReleaseExtensions.Keys) {
                    $path = "/download/$product/$rid"
                    if ($landing.Content.Contains("href=`"$path`"")) {
                        $download = Get-SiteResponse $path 302 -RetryAfter ([ref]$retryAfter)
                        $asset = Get-ReleaseAssetName -Product $products[$product] -RuntimeIdentifier $rid -Tag $tag
                        $expected = "https://github.com/clcdpc/sip-testing-tool/releases/download/$tag/$asset"
                        if ((($download.Headers['Location'] -join ', ') -replace '%2b', '+') -cne $expected) {
                            throw "$path did not redirect to $asset in GitHub release $tag."
                        }
                        $redirects++
                    } else {
                        $download = Get-SiteResponse $path 503 -RetryAfter ([ref]$retryAfter)
                        if ($download.Headers['Location']) { throw "$path must be unavailable without a redirect." }
                        $unavailable++
                    }
                }
            }
            foreach ($path in $retiredPaths) {
                if ($landing.Content.Contains("href=`"$path`"")) { throw "The landing page still advertises $path." }
                $download = Get-SiteResponse $path 410 -RetryAfter ([ref]$retryAfter)
                if ($download.Headers['Location']) { throw "$path must be retired without a redirect." }
            }
            Write-Host "Verified $redirects available application downloads and six retired macOS routes. Unavailable command-line routes: $unavailable."
            return
        } catch {
            if ($retryAfter -or $attempt -eq 4) { throw }
            Write-Warning "$($_.Exception.Message) Retrying in five seconds."
            Start-Sleep -Seconds 5
        }
    }
}

function Invoke-Wrangler {
    & $wrangler @args
}

function Get-CloudflareLogin {
    $PSNativeCommandUseErrorActionPreference = $false
    $identity = Invoke-Wrangler whoami --json 2>$null | Out-String
    if ($LASTEXITCODE -eq 0) { $identity | ConvertFrom-Json }
}

function Get-GitHubTokenStatus {
    $PSNativeCommandUseErrorActionPreference = $false
    $output = Invoke-Wrangler secret list --format json 2>&1
    $exitCode = $LASTEXITCODE
    $stderr = $output | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] }
    if ($exitCode -ne 0) {
        $diagnostic = ($stderr -join "`n") -replace '\x1b\[[0-9;]*m'
        # Wrangler 4.171.0 reports a missing Worker as a named CLI error.
        if ($exitCode -eq 1 -and $diagnostic -cmatch '(?m)^(?:X|✘) \[ERROR\] Worker "sip-tool-downloads" not found\.$') {
            return $null
        }
        throw "Wrangler secret list failed with exit code: $exitCode. $($diagnostic.Trim())"
    }
    foreach ($line in $stderr) { $Host.UI.WriteErrorLine([string]$line) }
    $secrets = $output | Where-Object { $_ -is [string] } | Out-String | ConvertFrom-Json
    return [bool]($secrets | Where-Object { $_.name -ceq 'GITHUB_TOKEN' -and $_.type -ceq 'secret_text' })
}

if ($DryRun -and $VerifyOnly) { throw 'Choose either DryRun or VerifyOnly.' }
if ($RotateToken -and ($DryRun -or $VerifyOnly)) { throw 'RotateToken cannot be combined with DryRun or VerifyOnly.' }
$verifyFlag = if ($RequireArm64) { ' -RequireArm64' } else { '' }
$verifyAgain = "Run 'pwsh -File ./Deploy.ps1 -VerifyOnly$verifyFlag' to retry verification without redeploying."
if ($VerifyOnly) {
    try { Test-Production } catch { throw "HTTP verification failed. $($_.Exception.Message) $verifyAgain" }
    return
}

$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }
$savedAccountId = $env:CLOUDFLARE_ACCOUNT_ID
$failure = 'Pre-deployment checks failed'
$secretStatus = ''
Push-Location -LiteralPath $PSScriptRoot
try {
    $nodeVersion = [version]((& node --version).TrimStart('v'))
    if ($nodeVersion -lt [version]'22.12') { throw 'Wrangler 4.171.0 requires Node.js 22.12 or later.' }
    & $npm ci --include=dev --no-audit --no-fund
    $wrangler = Join-Path $PSScriptRoot 'node_modules/.bin/wrangler'
    if ($IsWindows) { $wrangler += '.cmd' }
    if (!(Test-Path -LiteralPath $wrangler -PathType Leaf)) { throw "Wrangler executable not found at '$wrangler' after npm ci." }
    & $npm test
    Invoke-Wrangler deploy --dry-run
    if ($DryRun) { return }

    $identity = Get-CloudflareLogin
    if (!$identity.loggedIn) {
        $scopes = @('account:read', 'user:read', 'workers:write', 'workers_scripts:write', 'workers_routes:write', 'zone:read')
        Invoke-Wrangler login --scopes @scopes
        $identity = Get-CloudflareLogin
    }
    if (!$identity.loggedIn) { throw 'Sign in to the Cloudflare account that manages clcohio.org.' }

    if (!$AccountId -and $savedAccountId) { $AccountId = $savedAccountId }
    if (!$AccountId -and $identity.accounts.Count -eq 1) { $AccountId = $identity.accounts[0].id }
    if (!$AccountId) {
        $identity.accounts | Format-Table name, id | Out-Host
        $AccountId = Read-Host 'Enter the Cloudflare account ID that manages clcohio.org'
    }
    $account = $identity.accounts | Where-Object id -EQ $AccountId
    if (!$account) { throw 'Choose a Cloudflare account ID available to the current Wrangler login.' }
    $env:CLOUDFLARE_ACCOUNT_ID = $account.id

    $hasSecret = Get-GitHubTokenStatus
    $provisionToken = !$hasSecret -or $RotateToken
    Test-ClickOnceOrigin

    $confirmation = "Type DEPLOY to update sip-tool-downloads in '$($account.name)' ($AccountId)"
    if ($provisionToken) {
        $action = if ($hasSecret) { 'replace the existing' } else { 'create the required' }
        Write-Host "Wrangler will prompt you to $action GITHUB_TOKEN secret. Saving it can deploy a Worker version immediately."
        $confirmation += " and $action GITHUB_TOKEN secret"
    }
    if ((Read-Host $confirmation) -cne 'DEPLOY') {
        Write-Host 'Deployment cancelled.'
        return
    }

    if ($provisionToken) {
        $failure = 'GITHUB_TOKEN provisioning failed or was cancelled'
        $savedLogSanitize = $env:WRANGLER_LOG_SANITIZE
        try {
            # Keep Wrangler's debug logs sanitized even if the caller disabled sanitization.
            $env:WRANGLER_LOG_SANITIZE = 'true'
            Invoke-Wrangler secret put GITHUB_TOKEN
        } finally {
            $env:WRANGLER_LOG_SANITIZE = $savedLogSanitize
        }
        # Declining Wrangler's draft creation prompt exits successfully.
        if ($null -eq $hasSecret -and !(Get-GitHubTokenStatus)) {
            throw 'GITHUB_TOKEN is missing after Wrangler secret put.'
        }
        $secretStatus = 'GITHUB_TOKEN was saved. '
    }

    # A noninteractive Wrangler deploy cannot fall back to a default-scope login.
    $failure = if ($provisionToken) { "${secretStatus}Saving it may already have deployed a Worker version. Wrangler deployment failed" }
               else { 'Wrangler deployment failed' }
    Invoke-Wrangler deploy | ForEach-Object { Write-Host $_ }
} catch {
    throw "$failure. $($_.Exception.Message)"
} finally {
    $env:CLOUDFLARE_ACCOUNT_ID = $savedAccountId
    Pop-Location
}

try { Test-Production } catch { throw "${secretStatus}The Worker is deployed. HTTP verification failed. $($_.Exception.Message) $verifyAgain" }
