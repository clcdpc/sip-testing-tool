#Requires -Version 7.4
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$VerifyOnly,
    [ValidatePattern('^[a-fA-F0-9]{32}$')][string]$AccountId,
    [switch]$RotateToken
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$ProgressPreference = 'SilentlyContinue'
$site = 'https://siptool.clcohio.org'

function Get-SiteResponse([string]$Path, [int]$ExpectedStatus = 0, [string]$Method = 'Head') {
    # PowerShell emits a nonterminating error alongside the first redirect response.
    $response = Invoke-WebRequest -Uri "$site$Path" -Method $Method -MaximumRedirection 0 -SkipHttpErrorCheck `
        -TimeoutSec 10 -OperationTimeoutSeconds 10 -ErrorAction SilentlyContinue -ErrorVariable responseErrors
    if (!$response -and $responseErrors) { throw $responseErrors[0] }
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
    $assets = [ordered]@{
        'windows' = 'win-x64_{0}.zip'
        'linux' = 'linux-x64_{0}.AppImage'
        'mac-arm64' = 'osx-arm64_{0}.zip'
        'mac-x64' = 'osx-x64_{0}.zip'
    }
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $retryAfter = $null
        try {
            $landing = Get-SiteResponse '/' 200 Get
            $tag = if ($landing.Content -cmatch "Latest stable release <strong>($stableTag)</strong>") { $Matches[1] }
            $failure = if (!$tag) { 'The landing page has no stable release version.' }
            foreach ($platform in $assets.Keys) {
                $path = "/download/$platform"
                $download = Get-SiteResponse $path
                if ($download.StatusCode -in 429, 503 -and
                    [Net.Http.Headers.RetryConditionHeaderValue]::TryParse(($download.Headers['Retry-After'] -join ', '), [ref]$retryAfter)) {
                    $when = if ($retryAfter.Date) { "at $($retryAfter.Date.ToString('R'))" } else { "in $($retryAfter.Delta.TotalSeconds) seconds" }
                    throw "$path returned HTTP $($download.StatusCode) with Retry-After. Retry $when."
                }
                $asset = 'SIP-Testing-Tool_' + ($assets[$platform] -f $tag)
                $expected = "https://github.com/clcdpc/sip-testing-tool/releases/download/$tag/$asset"
                if ($download.StatusCode -ne 302) {
                    $failure = "$path returned HTTP $($download.StatusCode). Expected HTTP 302."
                } elseif ($tag -and (($download.Headers['Location'] -join ', ') -replace '%2b', '+') -cne $expected) {
                    $failure = "$path did not redirect to $asset in GitHub release $tag."
                }
            }
            if ($failure) { throw $failure }
            Write-Host 'Verified the landing page and the four GitHub asset redirects.'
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

if ($DryRun -and $VerifyOnly) { throw 'Choose either DryRun or VerifyOnly.' }
if ($RotateToken -and ($DryRun -or $VerifyOnly)) { throw 'RotateToken cannot be combined with DryRun or VerifyOnly.' }
$verifyAgain = "Run 'pwsh -File ./Deploy.ps1 -VerifyOnly' to retry verification without redeploying."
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

    $secrets = Invoke-Wrangler secret list --format json | Out-String | ConvertFrom-Json
    $hasSecret = $secrets | Where-Object { $_.name -ceq 'GITHUB_TOKEN' -and $_.type -ceq 'secret_text' }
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
