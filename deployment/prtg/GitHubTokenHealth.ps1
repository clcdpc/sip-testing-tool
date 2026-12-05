param(
    [string]$CredentialFile,
    [string]$WarningDays = '30',
    [string]$ErrorDays = '7'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
$VerbosePreference = 'SilentlyContinue'
$DebugPreference = 'SilentlyContinue'
$InformationPreference = 'SilentlyContinue'

function Write-PrtgError([string]$Message) {
    @{ prtg = @{ error = 1; text = $Message } } | ConvertTo-Json -Compress
}

$culture = [Globalization.CultureInfo]::InvariantCulture
$numberStyle = [Globalization.NumberStyles]::None
$warningThreshold = 0
$errorThreshold = 0
if (-not [int]::TryParse($WarningDays, $numberStyle, $culture, [ref]$warningThreshold) -or
    -not [int]::TryParse($ErrorDays, $numberStyle, $culture, [ref]$errorThreshold) -or
    $warningThreshold -le $errorThreshold) {
    Write-PrtgError 'Set nonnegative whole-day thresholds with WarningDays greater than ErrorDays.'
    return
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    Write-PrtgError 'Run this sensor on the Windows probe that holds the DPAPI credential.'
    return
}

try {
    $credential = Import-Clixml -LiteralPath $CredentialFile
    if ($credential -isnot [pscredential] -or $credential.Password.Length -eq 0) {
        throw 'Missing token credential.'
    }
} catch {
    Write-PrtgError 'Could not read or decrypt the GitHub token credential as the sensor account.'
    return
}

try {
    $response = Invoke-WebRequest -Uri 'https://api.github.com/user' -Method Get -UseBasicParsing `
        -TimeoutSec 15 -MaximumRedirection 0 -ErrorAction SilentlyContinue -ErrorVariable responseErrors `
        -UserAgent 'PRTG-GitHubTokenHealth' -Headers @{
            Accept = 'application/vnd.github+json'
            Authorization = 'Bearer ' + $credential.GetNetworkCredential().Password
            'X-GitHub-Api-Version' = '2026-03-10'
        }
    if (!$response -and $responseErrors) { throw $responseErrors[0] }
    $statusCode = [int]$response.StatusCode
} catch {
    $responseProperty = $_.Exception.PSObject.Properties['Response']
    $statusCode = 0
    if ($responseProperty -and $responseProperty.Value) {
        $statusCode = [int]$responseProperty.Value.StatusCode
    }
}

if ($statusCode -ne 200) {
    $message = switch ($statusCode) {
        401 { 'GitHub rejected the token (HTTP 401).' }
        { $_ -in 403, 429 } { "GitHub denied access or rate limited the request (HTTP $statusCode). Token validity could not be confirmed." }
        0 { 'Unable to verify the GitHub token due to a connection failure or timeout.' }
        default { "GitHub token verification failed (HTTP $statusCode)." }
    }
    Write-PrtgError $message
    return
}

$status = 0
$message = 'GitHub authenticated the token and did not report an expiration date.'
$expirationHeader = $response.Headers['GitHub-Authentication-Token-Expiration']
if ($null -ne $expirationHeader) {
    $format = "yyyy-MM-dd HH:mm:ss 'UTC'"
    $utc = [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal
    $expiration = [DateTimeOffset]::MinValue
    if (-not [DateTimeOffset]::TryParseExact(($expirationHeader -join ','), $format, $culture, $utc, [ref]$expiration)) {
        Write-PrtgError 'GitHub authenticated the token, but its expiration date could not be determined.'
        return
    }

    $days = ($expiration - [DateTimeOffset](Get-Date)).TotalDays
    $date = $expiration.ToString($format, $culture)
    $daysText = $days.ToString('0.00', $culture)
    $message = "GitHub token expires at $date ($daysText days remaining)."
    if ($days -le $errorThreshold) { $status = 2 }
    elseif ($days -le $warningThreshold) { $status = 1 }
    if ($days -le 0) { $message = "GitHub token expired at $date ($daysText days remaining)." }
}

@{
    prtg = @{
        result = @(@{
            channel = 'Expiration Status'
            value = $status
            limitmode = 1
            limitmaxwarning = 0
            limitmaxerror = 1
        })
        text = $message
    }
} | ConvertTo-Json -Depth 5 -Compress
