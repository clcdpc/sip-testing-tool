#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$deployScript = Join-Path $PSScriptRoot '../Deploy.ps1'
$wranglerPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'node_modules/.bin/wrangler'
if ($IsWindows) { $wranglerPath += '.cmd' }
$wranglerAvailable = $true
$testAccountId = 'a' * 32
$secretList = '[{"name":"GITHUB_TOKEN","type":"secret_text"}]'
$secretListError = $null
$secretListAfterPut = $null
$deploymentAnswer = 'DEPLOY'
$secretExitCode = 0
$failWrangler = $false
$expectedSite = 'https://siptool.clcohio.org'
$release = 'https://github.com/clcdpc/sip-testing-tool/releases/download/v3.0.2%2Bbuild.7'
$tag = 'v3.0.2+build.7'
$stableLanding = "Latest stable release <strong>$tag</strong>" + '<h2 id="console">SIP Console</h2><h2 id="mock-server">SIP Mock Server</h2>'
$stableLanding += '<a class="download" href="/download/windows"></a><a class="download" href="/download/linux"></a>'
$arm64Cards = '<a class="download" href="/download/windows-arm64"></a><a class="download" href="/download/linux-arm64"></a>'
$landingBody = $stableLanding
$retiredPaths = @(
    '/download/mac-arm64', '/download/mac-x64'
    '/download/console/osx-arm64', '/download/console/osx-x64'
    '/download/mock-server/osx-arm64', '/download/mock-server/osx-x64'
)
$locations = @{
    '/download/windows' = "$release/SIP-Testing-Tool_win-x64_$tag.zip"
    '/download/windows-arm64' = "$release/SIP-Testing-Tool_win-arm64_$tag.zip"
    '/download/linux' = "$release/SIP-Testing-Tool_linux-x64_$tag.AppImage"
    '/download/linux-arm64' = "$release/SIP-Testing-Tool_linux-arm64_$tag.AppImage"
}
$requests = [Collections.Generic.List[string]]::new()
$commands = [Collections.Generic.List[string]]::new()
$prompts = [Collections.Generic.List[string]]::new()
$sleeps = [Collections.Generic.List[int]]::new()
$clickOnce = [pscustomobject]@{ StatusCode = 200; BodyRead = $false }
$clickOnce | Add-Member ScriptProperty Content {
    $this.BodyRead = $true
    'unread ClickOnce body'
}
$overridePath = $null

function Invoke-WebRequest {
    [CmdletBinding()]
    param([uri]$Uri, $Method, $MaximumRedirection = -1, [switch]$SkipHttpErrorCheck, $TimeoutSec, $OperationTimeoutSeconds)

    $path = $Uri.AbsolutePath
    $requests.Add("$Method $path")
    if ($Uri.GetLeftPart([UriPartial]::Authority) -cne $expectedSite -or $MaximumRedirection -ne 0 -or !$SkipHttpErrorCheck -or
        $TimeoutSec -ne 10 -or $OperationTimeoutSeconds -ne 10) {
        throw 'Unexpected request options.'
    }
    if ($path -eq '/' -and $Method -eq 'Get') {
        if ($path -eq $overridePath) { return $overrideResponse }
        return @{ StatusCode = 200; Content = $landingBody }
    }
    if ($Method -ne 'Head') { throw "Expected HEAD for $path." }
    if ($path -in '/setup.exe', '/sip-testing-tool.application') { return $clickOnce }
    if ($path -eq $overridePath) { return $overrideResponse }
    if ($path -cin $retiredPaths) { return @{ StatusCode = 410; Headers = @{} } }
    if ($path -cmatch '^/download/(console|mock-server)/(win|linux)-(x64|arm64)$' -and !$locations.ContainsKey($path)) {
        return @{ StatusCode = 503; Headers = @{ 'Retry-After' = @('60') } }
    }
    if (!$locations.ContainsKey($path)) { throw "Unexpected path $path." }
    return @{ StatusCode = 302; Headers = @{ Location = @($locations[$path]) } }
}

function node { 'v24.0.0' }
function Read-Host([string]$Prompt) {
    if (($requests -join '|') -cne 'Head /setup.exe|Head /sip-testing-tool.application') {
        throw 'Expected ClickOnce checks before deployment confirmation.'
    }
    $commands.Add('confirm')
    $prompts.Add($Prompt)
    $deploymentAnswer
}
function Start-Sleep([int]$Seconds) { $sleeps.Add($Seconds) }
function npm.cmd { npm @args }
function npm {
    $command = $args -join ' '
    $commands.Add($command)
    switch ($command) {
        'ci --include=dev --no-audit --no-fund' { }
        'test' { }
        default { throw "Unexpected npm command $command." }
    }
}

function Test-Path([string]$LiteralPath, [string]$PathType) {
    if ($LiteralPath -cne $wranglerPath -or $PathType -ne 'Leaf') { throw "Unexpected executable check for '$LiteralPath'." }
    return $wranglerAvailable
}

function Invoke-TestWrangler {
    $command = $args -join ' '
    $commands.Add("wrangler $command")
    switch ($command) {
        'deploy --dry-run' { }
        'whoami --json' {
            $global:LASTEXITCODE = 0
            '{"loggedIn":true,"accounts":[{"name":"Test","id":"' + $testAccountId + '"}]}'
        }
        'secret list --format json' {
            $global:LASTEXITCODE = 0
            if ($secretListAfterPut -and $commands.Contains('wrangler secret put GITHUB_TOKEN')) {
                $secretListAfterPut
            } elseif ($secretListError) {
                $global:LASTEXITCODE = 1
                Write-Error $secretListError -ErrorAction Continue
            } else {
                $secretList
            }
        }
        'secret put GITHUB_TOKEN' {
            if ($env:WRANGLER_LOG_SANITIZE -cne 'true') { throw 'Expected Wrangler log sanitization during secret entry.' }
            $global:LASTEXITCODE = 0
            if ($secretExitCode) { pwsh -NoProfile -Command "exit $secretExitCode" }
        }
        'deploy' { if ($failWrangler) { pwsh -NoProfile -Command 'exit 1' } }
        default { throw "Unexpected Wrangler command $command." }
    }
}
Set-Alias -Name $wranglerPath -Value Invoke-TestWrangler

function Assert-DeployFailure([hashtable]$Parameters, [string]$Expected) {
    $output = [Collections.Generic.List[string]]::new()
    $message = try { & $deployScript @Parameters *>&1 | ForEach-Object { $output.Add([string]$_) } }
               catch { $_.Exception.Message }
    if (!$message -or !$message.Contains($Expected) -or ($output -cmatch 'Verified \d+ available application downloads')) {
        throw "Expected failure containing '$Expected'. Received '$message'."
    }
    return $message
}

& $deployScript -VerifyOnly *> $null
if ($requests.Count -ne 19 -or $clickOnce.BodyRead -or $commands.Count -or $sleeps.Count -or
    @($retiredPaths | Where-Object { !$requests.Contains("Head $_") }).Count) {
    throw 'VerifyOnly should check ClickOnce, two x64 redirects, eight unavailable CLI routes and six retired routes.'
}

$verifyOnly = @{ VerifyOnly = $true }
$requireArm64 = @{ VerifyOnly = $true; RequireArm64 = $true }
$null = Assert-DeployFailure $requireArm64 'The landing page does not advertise both ARM64 downloads.'
$landingBody += $arm64Cards
foreach ($parameters in @($verifyOnly, $requireArm64)) {
    $requests.Clear()
    $sleeps.Clear()
    & $deployScript @parameters *> $null
    if ($requests.Count -ne 21 -or !$requests.Contains('Head /download/windows-arm64') -or !$requests.Contains('Head /download/linux-arm64') -or $sleeps.Count) {
        throw 'Verification must check both advertised ARM64 redirects.'
    }
}
foreach ($overridePath in '/download/windows-arm64', '/download/linux-arm64') {
    $x64 = $overridePath.Replace('-arm64', '')
    $overrideResponse = @{ StatusCode = 302; Headers = @{ Location = @($locations[$x64]) } }
    $null = Assert-DeployFailure $verifyOnly "$overridePath did not redirect to SIP-Testing-Tool_"
}
$landingBody = $stableLanding + $arm64Cards
$toolPaths = @(foreach ($product in 'console', 'mock-server') {
    $prefix = if ($product -ceq 'console') { 'SIP-Console' } else { 'SIP-Mock-Server' }
    foreach ($rid in 'win-x64', 'win-arm64', 'linux-x64', 'linux-arm64') {
        $extension = if ($rid.StartsWith('win-')) { 'zip' } else { 'tar.gz' }
        $path = "/download/$product/$rid"
        $locations[$path] = "$release/${prefix}_${rid}_$tag.$extension"
        $path
    }
})
$landingBody += ($toolPaths | ForEach-Object { '<a href="' + $_ + '">Download</a>' }) -join ''
$overridePath = $null
$requests.Clear()
$output = & $deployScript -VerifyOnly -RequireArm64 *>&1 | Out-String
if ($requests.Count -ne 21 -or @($toolPaths | Where-Object { !$requests.Contains("Head $_") }).Count -or
    !$output.Contains('Verified 12 available application downloads')) {
    throw 'Verification must report 12 downloads for a complete combined release.'
}
$overridePath = '/download/mock-server/linux-arm64'
$overrideResponse = @{ StatusCode = 302; Headers = @{ Location = @($locations['/download/console/linux-arm64']) } }
$null = Assert-DeployFailure $verifyOnly "$overridePath did not redirect to SIP-Mock-Server_linux-arm64_"
$landingBody = $stableLanding
foreach ($path in $toolPaths) { $locations.Remove($path) }
$null = Assert-DeployFailure $verifyOnly "$overridePath returned HTTP 302. Expected HTTP 503."
$overridePath = '/download/windows'
foreach ($location in @(
    $locations['/download/linux']
    ($locations[$overridePath] -replace '/v3\.0\.2%2Bbuild\.7/', '/v3.0.3/')
    ($locations[$overridePath] -replace '/clcdpc/', '/another-owner/')
)) {
    $sleeps.Clear()
    $overrideResponse = @{ StatusCode = 302; Headers = @{ Location = @($location) } }
    $null = Assert-DeployFailure $verifyOnly "$overridePath did not redirect to SIP-Testing-Tool_win-x64_$tag.zip"
    if (($sleeps -join ',') -ne '5,5,5') { throw 'Expected the bounded propagation retries.' }
}

$landingBody = $stableLanding.Replace('<a class="download" href="/download/linux"></a>', '')
$null = Assert-DeployFailure $verifyOnly 'The landing page is missing the /download/linux link.'

$landingBody = 'Downloads are available on GitHub Releases.'
$retryDate = [DateTime]::UtcNow.AddMinutes(2).ToString('R')
foreach ($overridePath in '/', '/download/linux') {
    $requestCount = if ($overridePath -eq '/') { 3 } else { 5 }
    foreach ($case in @(
        @{ Status = 503; Header = '120'; When = 'in 120 seconds' }
        @{ Status = 429; Header = $retryDate; When = "at $retryDate" }
    )) {
        $requests.Clear()
        $sleeps.Clear()
        $overrideResponse = @{ StatusCode = $case.Status; Headers = @{ 'Retry-After' = @($case.Header) } }
        $message = Assert-DeployFailure $verifyOnly "$overridePath returned HTTP $($case.Status) with Retry-After. Retry $($case.When)."
        if (!$message.Contains('Deploy.ps1 -VerifyOnly') -or $requests.Count -ne $requestCount -or $sleeps.Count) {
            throw "Expected a rate limit on $overridePath to stop verification and report how to retry."
        }
    }
}

$overridePath = '/'
$overrideResponse = @{ StatusCode = 503; Headers = @{ 'Retry-After' = @('invalid') } }
$requests.Clear()
$sleeps.Clear()
$message = Assert-DeployFailure $verifyOnly '/ returned HTTP 503. Expected HTTP 200.'
if (!$message.Contains('Deploy.ps1 -VerifyOnly') -or $requests.Count -ne 6 -or ($sleeps -join ',') -ne '5,5,5') {
    throw 'Expected bounded retries when the landing page has no usable Retry-After.'
}

$landingBody = $stableLanding
$overridePath = '/download/mac-arm64'
$overrideResponse = @{ StatusCode = 410; Headers = @{ Location = @($locations['/download/windows']) } }
$null = Assert-DeployFailure $verifyOnly "$overridePath must be retired without a redirect."
$overrideResponse = @{ StatusCode = 301; Headers = @{ Location = @("$release/SIP-Testing-Tool_osx-arm64_$tag.zip") } }
$requests.Clear()
$deploy = @{ AccountId = $testAccountId }
$rotate = @{ AccountId = $testAccountId; RotateToken = $true }
$savedAccountId = $env:CLOUDFLARE_ACCOUNT_ID
try {
    $env:CLOUDFLARE_ACCOUNT_ID = $null
    $message = Assert-DeployFailure @{} 'The Worker is deployed. HTTP verification failed.'
} finally {
    $env:CLOUDFLARE_ACCOUNT_ID = $savedAccountId
}
if (!$message.Contains('Expected HTTP 410.') -or !$message.Contains('Deploy.ps1 -VerifyOnly') -or
    $commands.Contains('wrangler secret put GITHUB_TOKEN') -or $prompts[0].Contains('GITHUB_TOKEN') -or
    @($commands -ceq 'wrangler deploy').Count -ne 1 -or $clickOnce.BodyRead -or
    @($requests -ceq 'Head /setup.exe').Count -ne 2 -or @($requests -ceq 'Head /sip-testing-tool.application').Count -ne 2) {
    throw 'Expected one successful deploy with ClickOnce HEAD checks before and after and guidance to retry verification.'
}

$requests.Clear()
$message = Assert-DeployFailure $rotate 'GITHUB_TOKEN was saved. The Worker is deployed. HTTP verification failed.'
if (!$message.Contains('Deploy.ps1 -VerifyOnly')) { throw 'Expected guidance to retry HTTP verification after a rotation.' }

$overridePath = $null
$savedSecretList = $secretList
$listSecrets = 'wrangler secret list --format json'
$beforeConfirmation = "ci --include=dev --no-audit --no-fund|test|wrangler deploy --dry-run|wrangler whoami --json|$listSecrets"
$secretPut = 'wrangler secret put GITHUB_TOKEN'
$workerNotFound = "`e[31mX [ERROR]`e[0m `e[1mWorker `"sip-tool-downloads`" not found.`e[0m"
foreach ($case in @(
    @{ Secrets = '[]'; Parameters = $deploy; Action = 'create the required' }
    @{ Secrets = $savedSecretList; Parameters = $rotate; Action = 'replace the existing' }
    @{ Secrets = '[]'; Parameters = $rotate; Action = 'create the required' }
    @{ ListError = $workerNotFound; Parameters = $deploy; Action = 'create the required' }
)) {
    $secretList = $case.Secrets
    $secretListError = $case.ListError
    $secretListAfterPut = if ($secretListError) { $savedSecretList }
    $provisioningCommands = if ($secretListError) { "$secretPut|$listSecrets" } else { $secretPut }
    $commands.Clear()
    $requests.Clear()
    $prompts.Clear()
    $parameters = $case.Parameters
    $output = & $deployScript @parameters *>&1
    if (($commands -join '|') -cne "$beforeConfirmation|confirm|$provisioningCommands|wrangler deploy" -or
        $prompts[0] -cnotlike "Type DEPLOY* and $($case.Action) GITHUB_TOKEN secret" -or
        ($output -join ' ') -cnotlike '*Saving it can deploy a Worker version immediately.*' -or $requests.Count -ne 21) {
        throw "Expected to $($case.Action) secret after DEPLOY and then deploy and verify the Worker."
    }

    $commands.Clear()
    $requests.Clear()
    $deploymentAnswer = 'cancel'
    $output = & $deployScript @parameters *>&1
    $deploymentAnswer = 'DEPLOY'
    if (($commands -join '|') -cne "$beforeConfirmation|confirm" -or ($output -join ' ') -notlike '*Deployment cancelled.*') {
        throw 'Cancelling deployment must stop before any secret or Worker changes.'
    }
}

$secretListError = $workerNotFound
foreach ($secretListAfterPut in $null, '[]') {
    $commands.Clear()
    $requests.Clear()
    $message = Assert-DeployFailure $deploy 'GITHUB_TOKEN provisioning failed or was cancelled. GITHUB_TOKEN is missing after Wrangler secret put.'
    if (($commands -join '|') -cne "$beforeConfirmation|confirm|$secretPut|$listSecrets" -or $requests.Count -ne 2) {
        throw 'A successful secret put exit without the required secret must stop deployment.'
    }
}
$secretListAfterPut = $null

foreach ($secretListError in 'X [ERROR] Authentication error [code: 10000]', 'X [ERROR] Permission denied.',
    'X [ERROR] fetch failed', 'X [ERROR] Worker "another-worker" not found.') {
    $commands.Clear()
    $requests.Clear()
    $message = Assert-DeployFailure $deploy 'Pre-deployment checks failed. Wrangler secret list failed'
    if (!$message.Contains($secretListError) -or ($commands -join '|') -cne $beforeConfirmation -or $requests.Count) {
        throw 'Secret list failures must stop before confirmation and report the diagnostic.'
    }
}
$secretListError = $null

$secretList = '[]'
foreach ($secretExitCode in 1, 130) {
    $commands.Clear()
    $requests.Clear()
    $message = Assert-DeployFailure $deploy 'GITHUB_TOKEN provisioning failed or was cancelled.'
    if (($commands -join '|') -cne "$beforeConfirmation|confirm|$secretPut" -or $requests.Count -ne 2 -or
        !$message.Contains("exit code: $secretExitCode")) {
        throw 'Failed or cancelled secret provisioning must stop before deployment and report the native failure.'
    }
}
$secretExitCode = 0
$secretList = $savedSecretList
$requests.Clear()
$failWrangler = $true
$null = Assert-DeployFailure $deploy 'Wrangler deployment failed.'
if ($requests.Count -ne 2) { throw 'Expected only the pre-deployment HEAD checks after a Wrangler failure.' }

$commands.Clear()
$requests.Clear()
$null = Assert-DeployFailure $rotate 'GITHUB_TOKEN was saved. Saving it may already have deployed a Worker version. Wrangler deployment failed.'
if (($commands -join '|') -cne "$beforeConfirmation|confirm|$secretPut|wrangler deploy" -or $requests.Count -ne 2) {
    throw 'Expected to report the saved secret and stop before verification after the subsequent deployment fails.'
}

$commands.Clear()
$requests.Clear()
$secretList = '[]'
& $deployScript -DryRun *> $null
if (($commands -join '|') -cne 'ci --include=dev --no-audit --no-fund|test|wrangler deploy --dry-run' -or $requests.Count) {
    throw 'DryRun should stop after the local checks.'
}

$commands.Clear()
foreach ($mode in 'DryRun', 'VerifyOnly') {
    $null = Assert-DeployFailure @{ RotateToken = $true; $mode = $true } 'RotateToken cannot be combined with DryRun or VerifyOnly.'
}
$null = Assert-DeployFailure @{ DryRun = $true; VerifyOnly = $true } 'Choose either DryRun or VerifyOnly.'
if ($commands.Count -or $requests.Count) { throw 'Invalid parameter combinations must fail before running any checks.' }

$wranglerAvailable = $false
$null = Assert-DeployFailure @{ DryRun = $true } "Wrangler executable not found at '$wranglerPath' after npm ci."

Write-Output 'Deployment script tests passed.'
# The simulated native failure leaves a nonzero exit code even when the assertions pass.
exit 0
