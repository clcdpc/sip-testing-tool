#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$RuntimeIdentifier,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CommandLineRelease.ps1')
if ($RuntimeIdentifier -cnotin $DesktopReleaseExtensions.Keys) { throw "Unsupported release runtime identifier: $RuntimeIdentifier" }
$nativeOs = if ($IsWindows) { 'win' } elseif ($IsLinux) { 'linux' } else { throw 'Packaged smoke tests require Windows or Linux.' }
$nativeArch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if ($RuntimeIdentifier -cne "$nativeOs-$nativeArch") { throw "Packaged smoke tests require a native $RuntimeIdentifier machine." }

function Invoke-PackageProcess([string]$Path, [string[]]$Arguments, [string]$TraceFile) {
    $start = [Diagnostics.ProcessStartInfo]::new($Path)
    $start.WorkingDirectory = $workingDirectory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    foreach ($key in $runtimeEnvironment.Keys) { $start.Environment[$key] = $runtimeEnvironment[$key] }
    if ($TraceFile) {
        $start.Environment['DOTNET_HOST_TRACE'] = '1'
        $start.Environment['DOTNET_HOST_TRACEFILE'] = $TraceFile
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) {
            $process.Kill($true)
            $null = $process.WaitForExit(5000)
            throw "Timed out waiting for $Path."
        }
        $output = $stdout.GetAwaiter().GetResult()
        $errors = $stderr.GetAwaiter().GetResult()
        if ($errors.Trim().Length) { throw "Unexpected stderr from ${Path}: $errors" }
        [pscustomobject]@{ Output = $output; ExitCode = $process.ExitCode }
    } finally { $process.Dispose() }
}

function Assert-SensorResult($Result, [int]$ExitCode, [string[]]$Values) {
    [xml]$xml = $Result.Output
    if ($Result.ExitCode -ne $ExitCode -or $xml.DocumentElement.Name -cne 'prtg') {
        throw "Expected PRTG XML with exit $ExitCode. Received exit $($Result.ExitCode): $($Result.Output)"
    }
    if ($ExitCode -eq 1) {
        if ($xml.prtg.error -ne '1' -or !$xml.prtg.text -or $xml.prtg.result) { throw "Expected a PRTG sensor error: $($Result.Output)" }
    } elseif (($xml.prtg.result.value -join ',') -ne ($Values -join ',') -or $xml.prtg.error -or
        @($xml.prtg.result | Where-Object { $_.valuelookup -cne 'prtg.standardlookups.boolean.statetrueok' }).Count -or
        (($Values -contains '0') -ne [bool]$xml.prtg.text)) {
        throw "Unexpected PRTG channel results: $($Result.Output)"
    }
}

function Read-MockLog([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    $reader = [IO.StreamReader]::new($stream)
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

$scratch = [IO.Directory]::CreateTempSubdirectory('sip-cli-smoke-')
try {
    $workingDirectory = Join-Path $scratch.FullName 'working directory with spaces'
    $emptyRuntime = Join-Path $scratch.FullName 'empty-dotnet-root'
    $null = [IO.Directory]::CreateDirectory($workingDirectory)
    $null = [IO.Directory]::CreateDirectory($emptyRuntime)
    $runtimeEnvironment = @{
        DOTNET_ROOT = $emptyRuntime
        DOTNET_ROOT_X64 = $emptyRuntime
        DOTNET_ROOT_ARM64 = $emptyRuntime
        DOTNET_MULTILEVEL_LOOKUP = '0'
        DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $scratch.FullName 'bundle-cache'
        DOTNET_HOST_TRACE = '0'
    }
    $products = @{}
    foreach ($product in 'sip-console', 'sip-mock-server') {
        $name = Get-ReleaseAssetName -Product $product -RuntimeIdentifier $RuntimeIdentifier -Tag "v$Version"
        $destination = Join-Path $scratch.FullName "extracted $product"
        & (Join-Path $PSScriptRoot 'VerifyCommandLineRelease.ps1') -Product $product -RuntimeIdentifier $RuntimeIdentifier `
            -Version $Version -PackagePath (Join-Path $Directory $name) -ExtractDirectory $destination
        $exe = Join-Path $destination ($product + $(if ($IsWindows) { '.exe' }))
        $products[$product] = $exe
        $trace = Join-Path $scratch.FullName "$product.host.log"
        $result = Invoke-PackageProcess $exe @('--version') $trace
        if ($result.ExitCode -ne 0 -or $result.Output.TrimEnd("`r", "`n") -cne $Version.Split('+')[0]) {
            throw "Incorrect $product --version (exit $($result.ExitCode)): $($result.Output)"
        }
        $hostTrace = Get-Content -Raw -LiteralPath $trace
        if ($hostTrace -cnotmatch 'Detected Single-File app bundle' -or $hostTrace -cnotmatch 'Executing as a self-contained app') {
            throw "$product did not start as a self-contained single-file application."
        }
        $result = Invoke-PackageProcess $exe @('--help')
        if ($result.ExitCode -ne 0 -or $result.Output -cnotmatch "^Usage: $product " -or !$result.Output.Contains('--version')) {
            throw "Incorrect $product --help (exit $($result.ExitCode)): $($result.Output)"
        }
    }
    $console = $products['sip-console']
    Assert-SensorResult (Invoke-PackageProcess $console @('{"Commands":[')) 1
    $example = Join-Path (Split-Path -Parent $console) 'Examples/mock-standard.json'
    $commandFile = Join-Path $workingDirectory 'mock commands.json'

    foreach ($strict in @($false, $true)) {
        $arguments = @('--standard-port', '0', '--polaris-port', '0', '--log', 'quiet')
        if ($strict) { $arguments += '--strict-auth' }
        $stdout = Join-Path $scratch.FullName 'mock.stdout.log'
        $stderr = Join-Path $scratch.FullName 'mock.stderr.log'
        $options = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{} }
        $server = Start-Process -FilePath $products['sip-mock-server'] -ArgumentList $arguments -PassThru `
            -WorkingDirectory $workingDirectory -RedirectStandardOutput $stdout -RedirectStandardError $stderr -Environment $runtimeEnvironment @options
        try {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            do {
                $log = Read-MockLog $stdout
                $standard = [regex]::Match($log, '(?m)^Standard SIP2 listening on 127\.0\.0\.1:([0-9]+)\r?$')
                $polaris = [regex]::Match($log, '(?m)^Polaris listening on 127\.0\.0\.1:([0-9]+)\r?$')
                if ($standard.Success -and $polaris.Success) { break }
                if ($server.HasExited -or $timer.Elapsed.TotalSeconds -ge 25) {
                    throw "Mock server failed to start both listeners. $log $(Read-MockLog $stderr)"
                }
                Start-Sleep -Milliseconds 50
            } while ($true)
            $standardPort = [int]$standard.Groups[1].Value
            $polarisPort = [int]$polaris.Groups[1].Value
            $endpoints = @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
                Where-Object Port -in $standardPort, $polarisPort)
            if ($standardPort -eq $polarisPort -or $endpoints.Count -ne 2 -or
                @($endpoints | Where-Object Address -ne ([Net.IPAddress]::Loopback)).Count) {
                throw 'Expected both mock listeners on distinct IPv4 loopback ports.'
            }

            $sequence = Get-Content -Raw -LiteralPath $example | ConvertFrom-Json
            $sequence.Port = $standardPort
            if (!$strict) {
                $sequence.Commands[0].VariableFields.CN = 'fictional-terminal'
                $sequence.Commands[0].VariableFields.CO = 'fictional-password'
            }
            $sequence | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $commandFile -Encoding utf8
            Assert-SensorResult (Invoke-PackageProcess $console @($commandFile)) 0 @('1', '1', '1', '1')

            $sequence.Port = $polarisPort
            $sequence.Commands[2].VariableFields.AA = 'nvelin'
            $sequence.Commands[2].SuccessRegex = 'PB10000000000001\|'
            $inline = $sequence | ConvertTo-Json -Depth 8 -Compress
            Assert-SensorResult (Invoke-PackageProcess $console @($inline)) 0 @('1', '1', '1', '1')

            if ($strict) {
                $sequence.Commands = $sequence.Commands[0..1]
                $sequence.Commands[0].VariableFields.CO = 'incorrect-fictional-password'
                $inline = $sequence | ConvertTo-Json -Depth 8 -Compress
                Assert-SensorResult (Invoke-PackageProcess $console @($inline)) 0 @('0', '1')
            }

            if ($IsWindows) {
                $result = Invoke-PackageProcess (Join-Path $PSHOME 'pwsh.exe') @('-NoProfile', '-NonInteractive', '-File',
                    (Join-Path $PSScriptRoot 'StopMockServerTestProcess.ps1'), '-TargetProcessId', $server.Id.ToString())
                if ($result.ExitCode -ne 0) { throw 'Could not send Ctrl+C to the mock server.' }
            } else {
                & /bin/kill -INT $server.Id
                if ($LASTEXITCODE -ne 0) { throw 'Could not send SIGINT to the mock server.' }
            }
            if (!$server.WaitForExit(10000) -or $server.ExitCode -ne 0) { throw 'The mock server did not shut down cleanly.' }
        } finally {
            if (!$server.HasExited) {
                $server.Kill($true)
                $null = $server.WaitForExit(5000)
            }
            $server.Dispose()
        }
    }
    Write-Host "Verified packaged command-line startup, PRTG XML and both mock profiles on $RuntimeIdentifier."
} finally {
    Remove-CommandLineScratchDirectory $scratch
}
