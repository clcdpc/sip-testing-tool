$ErrorActionPreference = 'Stop'

class MockGitHubHttpException : Exception {
    [object]$Response

    MockGitHubHttpException([int]$statusCode, [string]$message) : base($message) {
        $this.Response = @{ StatusCode = $statusCode }
    }
}

$sensorPath = Join-Path $PSScriptRoot '../GitHubTokenHealth.ps1'
$credentialFile = Join-Path ([IO.Path]::GetTempPath()) "github-token-$([guid]::NewGuid()).credential"
$fakeToken = 'fake-prtg-test-token'
$now = [DateTimeOffset]::new(2026, 12, 4, 7, 0, 0, [TimeSpan]::FromHours(-5))
$httpStatus = 200
$expirationHeader = $null
$requests = [Collections.Generic.List[object]]::new()

function Get-Date { $now }

function Invoke-WebRequest {
    [CmdletBinding()]
    param($Uri, $Method, [switch]$UseBasicParsing, $TimeoutSec, $MaximumRedirection, $UserAgent, $Headers)

    $requests.Add($PSBoundParameters)
    if ($httpStatus -eq 0) { throw [TimeoutException]::new($fakeToken) }
    if ($httpStatus -ne 200) { throw [MockGitHubHttpException]::new($httpStatus, $fakeToken) }
    $responseHeaders = @{}
    if ($null -ne $expirationHeader) {
        $responseHeaders['GitHub-Authentication-Token-Expiration'] = $expirationHeader
    }
    return @{ StatusCode = 200; Headers = $responseHeaders }
}

function Invoke-Sensor([hashtable]$Parameters = @{ CredentialFile = $credentialFile }, [int]$ExpectedRequests = 1) {
    $requests.Clear()
    $output = @(& $sensorPath @Parameters *>&1)
    if ($output.Count -ne 1 -or $output[0] -isnot [string] -or $output[0].Contains($fakeToken)) {
        throw 'The sensor must emit one JSON string without the token.'
    }
    if ($requests.Count -ne $ExpectedRequests) {
        throw "Expected $ExpectedRequests GitHub requests and observed $($requests.Count)."
    }
    foreach ($request in $requests) {
        if ($request.Uri -cne 'https://api.github.com/user' -or $request.Method -ne 'Get' -or
            !$request.UseBasicParsing -or $request.TimeoutSec -ne 15 -or $request.MaximumRedirection -ne 0 -or
            !$request.UserAgent -or $request.Headers.Accept -cne 'application/vnd.github+json' -or
            $request.Headers['X-GitHub-Api-Version'] -cne '2026-03-10' -or
            $request.Headers.Authorization -cne "Bearer $fakeToken") {
            throw 'Unexpected GitHub request options.'
        }
    }
    return (ConvertFrom-Json -InputObject $output[0]).prtg
}

function Assert-Channel($Result, [int]$Status, [string]$MessagePart) {
    $channel = $Result.result[0]
    if ($Result.error -or $Result.result.Count -ne 1 -or $channel.channel -cne 'Expiration Status' -or
        $channel.value -ne $Status -or $channel.limitmode -ne 1 -or
        $channel.limitmaxwarning -ne 0 -or $channel.limitmaxerror -ne 1 -or !$Result.text.Contains($MessagePart)) {
        throw "Unexpected expiration channel or message for expected status $Status and '$MessagePart'."
    }
}

function Assert-PrtgError($Result, [string]$MessagePart) {
    if ($Result.error -ne 1 -or $Result.result -or !$Result.text.Contains($MessagePart)) {
        throw "Expected a PRTG error containing '$MessagePart'."
    }
}

try {
    $password = ConvertTo-SecureString $fakeToken -AsPlainText -Force
    [pscredential]::new('GitHub', $password) | Export-Clixml -LiteralPath $credentialFile

    Assert-Channel (Invoke-Sensor) 0 'did not report an expiration date'

    $invariant = [Globalization.CultureInfo]::InvariantCulture
    $originalCulture = [Threading.Thread]::CurrentThread.CurrentCulture
    [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo('de-DE')
    foreach ($case in @(
        @{ Days = 30; Seconds = 1; Expected = 0 },
        @{ Days = 30; Seconds = 0; Expected = 1 },
        @{ Days = 7; Seconds = 1; Expected = 1 },
        @{ Days = 7; Seconds = 0; Expected = 2 },
        @{ Days = 0; Seconds = 0; Expected = 2 },
        @{ Days = -1; Seconds = 0; Expected = 2 }
    )) {
        $end = $now.ToUniversalTime().AddDays($case.Days).AddSeconds($case.Seconds)
        $expirationHeader = @($end.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", $invariant))
        $result = Invoke-Sensor
        Assert-Channel $result $case.Expected $expirationHeader[0]
        if (!$result.text.Contains("$($case.Days).00 days remaining") -or
            ($case.Days -le 0 -and !$result.text.Contains('expired at'))) {
            throw 'Unexpected token lifetime in the PRTG message.'
        }
    }

    $expirationHeader = $now.ToUniversalTime().AddDays(10).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", $invariant)
    Assert-Channel (Invoke-Sensor @{ CredentialFile = $credentialFile; WarningDays = '20'; ErrorDays = '10' }) 2 '10.00 days remaining'
    Assert-PrtgError (Invoke-Sensor @{ WarningDays = 'six' } 0) 'whole-day thresholds'

    foreach ($expirationHeader in @($fakeToken, '2026-02-30 00:00:00 UTC', '')) {
        Assert-PrtgError (Invoke-Sensor) 'expiration date could not be determined'
    }

    foreach ($case in @(
        @{ Code = 302; Message = 'verification failed (HTTP 302)' },
        @{ Code = 401; Message = 'rejected the token' },
        @{ Code = 403; Message = 'Token validity could not be confirmed' },
        @{ Code = 429; Message = 'Token validity could not be confirmed' },
        @{ Code = 500; Message = 'verification failed (HTTP 500)' },
        @{ Code = 0; Message = 'connection failure or timeout' }
    )) {
        $httpStatus = $case.Code
        Assert-PrtgError (Invoke-Sensor) $case.Message
    }

    Assert-PrtgError (Invoke-Sensor @{ CredentialFile = "$credentialFile.missing" } 0) 'read or decrypt'
    $locked = [IO.File]::Open($credentialFile, 'Open', 'Read', 'None')
    try {
        Assert-PrtgError (Invoke-Sensor -ExpectedRequests 0) 'read or decrypt'
    } finally {
        $locked.Dispose()
    }
} finally {
    if ($originalCulture) { [Threading.Thread]::CurrentThread.CurrentCulture = $originalCulture }
    if (Test-Path -LiteralPath $credentialFile) { Remove-Item -LiteralPath $credentialFile }
}

Write-Output "PRTG token health tests passed on PowerShell $($PSVersionTable.PSVersion)."
