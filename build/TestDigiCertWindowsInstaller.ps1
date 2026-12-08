#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$pinPath = Join-Path $PSScriptRoot 'DigiCertWindowsInstaller.psd1'
$pin = Import-PowerShellDataFile -LiteralPath $pinPath
if ($pin.Sha256 -isnot [string] -or $pin.Sha256 -notmatch '\A[0-9a-fA-F]{64}\z') {
    throw 'The checked-in DigiCert MSI pin is missing its SHA-256 digest.'
}
$scratch = [IO.Directory]::CreateTempSubdirectory('sip-digicert-tests-')
$previousRunnerTemp = $env:RUNNER_TEMP
$previousGitHubPath = $env:GITHUB_PATH
$fixture = @{
    MsiContent = 'offline installer fixture'
    PathEntry = 'existing runner path'
}

function Import-PowerShellDataFile([string]$LiteralPath) {
    if ($LiteralPath -cne $pinPath) { throw 'Unexpected installer pin path.' }
    $config = $pin.Clone()
    $config.Sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($fixture.MsiContent)))
    switch ($fixture.Scenario) {
        'missing-digest' { $config.Remove('Sha256') }
        'malformed-digest' { $config.Sha256 = 'invalid checksum' }
    }
    $config
}

function Invoke-WebRequest([string]$Uri, [string]$OutFile, [int]$MaximumRedirection, [int]$TimeoutSec, [int]$OperationTimeoutSeconds) {
    if ($Uri -cne $pin.Url -or $fixture.DownloadPath -or [IO.Path]::GetDirectoryName($OutFile) -cne $env:RUNNER_TEMP) {
        throw 'Expected one download from the pinned URL into RUNNER_TEMP.'
    }
    $fixture.DownloadPath = $OutFile
    $content = if ($fixture.Scenario -eq 'checksum-mismatch') { 'different fixture bytes' } else { $fixture.MsiContent }
    [IO.File]::WriteAllText($OutFile, $content)
    if ($fixture.Scenario -eq 'download-failed') { throw 'Fixture download failed.' }
}

function Get-AuthenticodeSignature([string]$LiteralPath) {
    if ($LiteralPath -cne $fixture.DownloadPath) { throw 'Expected the signature check on the downloaded MSI.' }
    $fixture.SignaturePath = $LiteralPath
    @{
        Status = if ($fixture.Scenario -eq 'invalid-signature') { 'NotTrusted' } else { 'Valid' }
        SignatureType = 'Authenticode'
        SignerCertificate = @{
            Thumbprint = if ($fixture.Scenario -eq 'wrong-publisher') { '0' * 40 } else { $pin.PublisherThumbprint }
        }
    }
}

function Start-Process([string]$FilePath, [string]$ArgumentList, [switch]$Wait, [switch]$PassThru, [string]$WindowStyle) {
    $fixture.InstallCalls++
    $expectedArguments = '/i "{0}" /qn /norestart INSTALLDIR="{1}"' -f $fixture.DownloadPath, $fixture.ToolsDirectory
    if ([IO.Path]::GetFileName($FilePath) -cne 'msiexec.exe' -or $ArgumentList -cne $expectedArguments -or
        !$Wait -or !$PassThru -or $fixture.SignaturePath -cne $fixture.DownloadPath) {
        throw 'Expected unattended installation of the same MSI that passed verification.'
    }
    if ($fixture.Scenario -eq 'install-failed') { return @{ ExitCode = 1603 } }
    if ($fixture.Scenario -ne 'missing-smctl') {
        $null = [IO.Directory]::CreateDirectory($fixture.ToolsDirectory)
        [IO.File]::WriteAllText((Join-Path $fixture.ToolsDirectory 'smctl.exe'), 'fixture')
    }
    @{ ExitCode = 0 }
}

function certutil.exe {
    if (($args -join ' ') -cne '-csplist') { throw 'Expected a local KSP registration check.' }
    $global:LASTEXITCODE = 0
    if ($fixture.Scenario -ne 'missing-ksp') { 'Provider Name: DigiCert Software Trust Manager KSP' }
}

try {
    $cases = @(
        @{ Scenario = 'success'; Installs = 1 }
        @{ Scenario = 'missing-digest'; Error = '*64-digit SHA-256 digest*' }
        @{ Scenario = 'malformed-digest'; Error = '*64-digit SHA-256 digest*' }
        @{ Scenario = 'download-failed'; Error = '*Fixture download failed*' }
        @{ Scenario = 'checksum-mismatch'; Error = '*SHA-256 mismatch*' }
        @{ Scenario = 'invalid-signature'; Error = '*valid embedded Authenticode signature*' }
        @{ Scenario = 'wrong-publisher'; Error = '*reviewed DigiCert, Inc. publisher certificate*' }
        @{ Scenario = 'install-failed'; Error = '*installation failed*exit 1603*'; Installs = 1 }
        @{ Scenario = 'missing-smctl'; Error = '*smctl.exe is missing*'; Installs = 1 }
        @{ Scenario = 'missing-ksp'; Error = '*Key Storage Provider is missing*'; Installs = 1 }
    )
    foreach ($case in $cases) {
        $fixture.Scenario = $case.Scenario
        $fixture.DownloadPath = $null
        $fixture.SignaturePath = $null
        $fixture.InstallCalls = 0
        $env:RUNNER_TEMP = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName "runner $($case.Scenario)")).FullName
        $env:GITHUB_PATH = Join-Path $env:RUNNER_TEMP 'path.txt'
        $fixture.ToolsDirectory = Join-Path $env:RUNNER_TEMP 'sip-digicert-tools'
        [IO.File]::WriteAllLines($env:GITHUB_PATH, [string[]]@($fixture.PathEntry))
        $failed = $false
        try {
            & (Join-Path $PSScriptRoot 'InstallDigiCertWindowsTools.ps1') 6>$null
        } catch {
            if (!$case.Error -or $_.Exception.Message -notlike $case.Error) { throw "Unexpected result for $($case.Scenario): $_" }
            $failed = $true
        }
        if ($failed -ne [bool]$case.Error -or $fixture.InstallCalls -ne [int]$case.Installs) {
            throw "Incorrect MSI execution outcome for $($case.Scenario)."
        }
        if ((Get-ChildItem -LiteralPath $env:RUNNER_TEMP -File -Filter '*.msi').Count) {
            throw "Temporary MSI was left after $($case.Scenario)."
        }
        $expectedPath = if ($failed) { $fixture.PathEntry } else { $fixture.PathEntry, $fixture.ToolsDirectory }
        $actualPath = [IO.File]::ReadAllLines($env:GITHUB_PATH)
        if (($actualPath -join [Environment]::NewLine) -cne ($expectedPath -join [Environment]::NewLine)) {
            throw "Unexpected runner PATH outcome for $($case.Scenario)."
        }
    }
    Write-Host "Verified $($cases.Count) offline DigiCert installer cases."
} finally {
    $env:RUNNER_TEMP = $previousRunnerTemp
    $env:GITHUB_PATH = $previousGitHubPath
    $temporaryRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ($scratch.Parent.FullName -ine $temporaryRoot -or !$scratch.Name.StartsWith('sip-digicert-tests-', [StringComparison]::Ordinal)) {
        throw 'The DigiCert installer test scratch directory is outside the expected temporary location.'
    }
    $scratch.Delete($true)
}
