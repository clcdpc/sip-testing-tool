#Requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidateSet('sip-console', 'sip-mock-server')][string]$Product,
    [Parameter(Mandatory)][string]$RuntimeIdentifier,
    [string]$Version = '0.0.0-dev',
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CommandLineRelease.ps1')
$null = Get-DesktopReleaseVersion -Version $Version -Build
$null = Get-ReleaseAssetName -Product $Product -RuntimeIdentifier $RuntimeIdentifier -Tag "v$Version"
$repository = Split-Path -Parent $PSScriptRoot
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repository "artifacts/cli/releases/$RuntimeIdentifier" }

$scratch = [IO.Directory]::CreateTempSubdirectory('sip-cli-publish-')
try {
    $publishDirectory = Join-Path $scratch.FullName 'publish'
    & dotnet publish (Join-Path $repository "src/$Product/$Product.csproj") --configuration Release --runtime $RuntimeIdentifier `
        --artifacts-path (Join-Path $scratch.FullName 'build') --output $publishDirectory `
        '-p:SipCommandLinePackage=true' '-p:DebugType=embedded' "-p:Version=$Version"
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $Product ($RuntimeIdentifier)." }

    & (Join-Path $PSScriptRoot 'PackageCommandLineRelease.ps1') -Product $Product -RuntimeIdentifier $RuntimeIdentifier `
        -Version $Version -PublishDirectory $publishDirectory -OutputDirectory $OutputDirectory
} finally {
    Remove-CommandLineScratchDirectory $scratch
}
