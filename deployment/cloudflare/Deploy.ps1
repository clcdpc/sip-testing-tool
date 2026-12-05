#Requires -Version 7.4
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$VerifyOnly,
    [ValidatePattern('^[a-fA-F0-9]{32}$')][string]$AccountId
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$ProgressPreference = 'SilentlyContinue'
$site = 'https://siptool.clcohio.org'

function Get-SiteResponse([string]$Path, [int]$ExpectedStatus, [string]$Method = 'Head') {
    # PowerShell emits a nonterminating error alongside the first redirect response.
    $response = Invoke-WebRequest -Uri "$site$Path" -Method $Method -MaximumRedirection 0 -SkipHttpErrorCheck `
        -TimeoutSec 10 -ErrorAction SilentlyContinue -ErrorVariable responseErrors
    if (!$response -and $responseErrors) { throw $responseErrors[0] }
    if ($response.StatusCode -ne $ExpectedStatus) {
        throw "$Path returned HTTP $($response.StatusCode). Expected HTTP $ExpectedStatus."
    }
    return $response
}

function Test-ClickOnceOrigin {
    $null = Get-SiteResponse '/setup.exe' 200
    $deployment = ([xml](Get-SiteResponse '/sip-testing-tool.application' 200 Get).Content).DocumentElement
    $manifestPath = ([string]$deployment.dependency.dependentAssembly.codebase).Replace('\', '/')
    if ($deployment.deployment.deploymentProvider.codebase -cne "$site/sip-testing-tool.application" -or
        $deployment.deployment.mapFileExtensions -cne 'true' -or
        $manifestPath -cnotmatch '^Application(?: |%20)Files/sip-testing-tool_[0-9]+(?:_[0-9]+){3}/[A-Za-z0-9_.-]+\.manifest$') {
        throw 'Unexpected ClickOnce deployment provider or application manifest path.'
    }
    $application = ([xml](Get-SiteResponse "/$manifestPath" 200 Get).Content).DocumentElement
    $launcher = $application.entryPoint.commandLine.file
    if ($launcher -cnotmatch '^[A-Za-z0-9_.-]+\.exe$') { throw 'Unexpected ClickOnce launcher path.' }
    $null = Get-SiteResponse ('/' + ($manifestPath -replace '[^/]+$', "$launcher.deploy")) 200
    Write-Host 'Verified the ClickOnce installer, manifests and launcher package.'
}

function Test-Production {
    Test-ClickOnceOrigin
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        try {
            $landing = Get-SiteResponse '/' 200 Get
            if (!$landing.Content.Contains('Latest stable release')) { throw 'The landing page has no stable release version.' }
            foreach ($platform in @('windows', 'linux', 'mac-arm64', 'mac-x64')) {
                $download = Get-SiteResponse "/download/$platform" 302
                if (@($download.Headers['Location'])[0] -cnotlike 'https://github.com/clcdpc/sip-testing-tool/releases/download/*') {
                    throw "The $platform download did not redirect to a SIP Testing Tool release asset."
                }
            }
            Write-Host 'Verified the landing page and the four GitHub asset redirects.'
            return
        } catch {
            if ($attempt -eq 4) { throw }
            Write-Warning "$($_.Exception.Message) Retrying in five seconds."
            Start-Sleep -Seconds 5
        }
    }
}

function Invoke-Wrangler {
    & $npm exec -- wrangler @args
}

function Get-CloudflareLogin {
    $PSNativeCommandUseErrorActionPreference = $false
    $identity = Invoke-Wrangler whoami --json 2>$null | Out-String
    if ($LASTEXITCODE -eq 0) { $identity | ConvertFrom-Json }
}

if ($DryRun -and $VerifyOnly) { throw 'Choose either DryRun or VerifyOnly.' }
if ($VerifyOnly) {
    Test-Production
    return
}

$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }
$savedAccountId = $env:CLOUDFLARE_ACCOUNT_ID
Push-Location -LiteralPath $PSScriptRoot
try {
    $nodeVersion = [version]((& node --version).TrimStart('v'))
    if ($nodeVersion -lt [version]'22.12') { throw 'Wrangler 4.171.0 requires Node.js 22.12 or later.' }
    & $npm ci --no-audit --no-fund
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

    if (!$AccountId) { $AccountId = $savedAccountId }
    if (!$AccountId -and $identity.accounts.Count -eq 1) { $AccountId = $identity.accounts[0].id }
    if (!$AccountId) {
        $identity.accounts | Format-Table name, id | Out-Host
        $AccountId = Read-Host 'Enter the Cloudflare account ID that manages clcohio.org'
    }
    $account = $identity.accounts | Where-Object id -EQ $AccountId
    if (!$account) { throw 'Choose a Cloudflare account ID available to the current Wrangler login.' }
    $env:CLOUDFLARE_ACCOUNT_ID = $account.id

    $secrets = Invoke-Wrangler secret list --format json | Out-String | ConvertFrom-Json
    if (!($secrets | Where-Object { $_.name -ceq 'GITHUB_TOKEN' -and $_.type -ceq 'secret_text' })) {
        throw "Add the GITHUB_TOKEN secret to sip-tool-downloads in the '$($account.name)' Cloudflare dashboard, then rerun Deploy.ps1. See README.md."
    }

    Test-ClickOnceOrigin
    if ((Read-Host "Type DEPLOY to update sip-tool-downloads in '$($account.name)' ($AccountId)") -cne 'DEPLOY') {
        Write-Host 'Deployment cancelled.'
        return
    }
    # A noninteractive Wrangler deploy cannot fall back to a default-scope login.
    Invoke-Wrangler deploy | ForEach-Object { Write-Host $_ }
    Test-Production
} finally {
    $env:CLOUDFLARE_ACCOUNT_ID = $savedAccountId
    Pop-Location
}
