param(
    [Parameter(Mandatory)][ValidateSet('osx-arm64', 'osx-x64')][string]$RuntimeIdentifier
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsMacOS) { throw 'Native Mac update tests require macOS.' }
$architecture = if ($RuntimeIdentifier -eq 'osx-arm64') { 'arm64' } else { 'x64' }
if ([System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString() -ine $architecture) {
    throw "Run the $RuntimeIdentifier test with the matching native PowerShell and .NET SDK."
}

$project = Join-Path $PSScriptRoot '../src/sip-testing-tool/sip-testing-tool.csproj'
$tests = Join-Path $PSScriptRoot '../tests/sip-desktop-tests/sip-desktop-tests.csproj'
$handoffFixture = Join-Path $PSScriptRoot '../tests/desktop-update-fixture/DesktopUpdateFixture.targets'
$fixtures = [IO.Directory]::CreateTempSubdirectory('sip-mac-update-fixtures-')
$previousFixtures = $env:SIP_MAC_UPDATE_FIXTURES
try {
    foreach ($name in @('old', 'new')) {
        $version = if ($name -eq 'old') { '90.0.0-beta.1' } else { '90.0.0-beta.2+build.001' }
        $publish = Join-Path $fixtures.FullName "$name-publish"
        $fixtureArguments = @()
        if ($name -eq 'old') { $fixtureArguments += "-p:CustomAfterMicrosoftCommonTargets=$handoffFixture" }
        dotnet publish $project --configuration Release -p:PublishProfile=macOS-$architecture -p:Version=$version `
            --artifacts-path (Join-Path $fixtures.FullName "$name-build") --output $publish @fixtureArguments
        if ($name -eq 'old') { Set-Content -LiteralPath (Join-Path $publish 'obsolete.txt') -Value 'Remove this on upgrade.' }
        $output = Join-Path $fixtures.FullName $name
        & (Join-Path $PSScriptRoot 'PackageDesktop.ps1') -RuntimeIdentifier $RuntimeIdentifier -PublishDirectory $publish -OutputDirectory $output -Version $version
    }
    $env:SIP_MAC_UPDATE_FIXTURES = $fixtures.FullName
    dotnet test $tests --configuration Release --filter 'TestCategory=MacOSUpdateIntegration' --logger 'console;verbosity=normal'
} finally {
    $env:SIP_MAC_UPDATE_FIXTURES = $previousFixtures
    $fixtures.Delete($true)
}
