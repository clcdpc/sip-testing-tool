#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CommandLineRelease.ps1')
$scratch = [IO.Directory]::CreateTempSubdirectory('sip-signing-tests-')
$previousRunnerTemp = $env:RUNNER_TEMP
$fixture = @{
    Thumbprint = 'a' * 40
    Credential = 'fixture client file'
    Marker = 'fixture signature'
    SignCalls = [Collections.Generic.List[string]]::new()
}

function smctl.exe {
    if (($args -join ' ') -cne 'windows certsync' -or !$env:SM_API_KEY -or !$env:SM_CLIENT_CERT_PASSWORD -or
        $env:SM_CLIENT_CERT_FILE_B64 -or [IO.File]::ReadAllText($env:SM_CLIENT_CERT_FILE) -cne $fixture.Credential -or
        !$env:SM_CLIENT_CERT_FILE.StartsWith($env:RUNNER_TEMP + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
        throw 'Certificate sync requires step-scoped credentials and a decoded client file in RUNNER_TEMP.'
    }
    $global:LASTEXITCODE = if ($fixture.Scenario -eq 'certsync-failed') { 1 } else { 0 }
}

function Get-Item {
    [CmdletBinding()]
    param([string]$LiteralPath, [switch]$Force)
    if ($LiteralPath -ceq "Cert:\CurrentUser\My\$($fixture.Thumbprint)") {
        return @{ HasPrivateKey = $fixture.Scenario -ne 'missing-key' }
    }
    Microsoft.PowerShell.Management\Get-Item @PSBoundParameters
}

function Get-AuthenticodeSignature([string]$LiteralPath) {
    if (![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($LiteralPath)).EndsWith($fixture.Marker)) {
        return @{ Status = 'NotSigned' }
    }
    if ($fixture.Scenario -eq 'packaging-failed') { [IO.File]::Delete($LiteralPath) }
    @{
        Status = if ($fixture.Scenario -eq 'tampered') { 'HashMismatch' } else { 'Valid' }
        SignatureType = 'Authenticode'
        SignerCertificate = @{ Thumbprint = if ($fixture.Scenario -eq 'wrong-signer') { 'b' * 40 } else { $fixture.Thumbprint } }
        TimeStamperCertificate = if ($fixture.Scenario -ne 'missing-timestamp') { 'fixture timestamp' }
    }
}

function Invoke-FixtureSignTool {
    $application = $args[-1]
    $operation = $args[0..($args.Count - 2)] -join ' '
    $global:LASTEXITCODE = 0
    if ($operation -ceq "sign /sha1 $($fixture.Thumbprint) /fd SHA256 /tr http://timestamp.digicert.com /td SHA256") {
        $fixture.SignCalls.Add([IO.Path]::GetFileName([IO.Path]::GetDirectoryName($application)))
        if ($fixture.Scenario -eq 'sign-failed') { $global:LASTEXITCODE = 1; return }
        [IO.File]::AppendAllText($application, $fixture.Marker)
    } elseif ($operation -ceq 'verify /pa /all /tw /v') {
        $fixture.VerifyCalls++
        if ($fixture.Scenario -eq 'verify-warning') { $global:LASTEXITCODE = 2 }
        if ($fixture.Scenario -eq 'final-signature-failed' -and $fixture.VerifyCalls -eq 2) { $global:LASTEXITCODE = 1 }
    } else {
        throw "Unexpected SignTool command: $operation"
    }
}

try {
    $env:RUNNER_TEMP = $scratch.FullName
    $version = '3.0.0-rc.1+build.2'
    $project = Join-Path $scratch.FullName 'Fixture.csproj'
    [IO.File]::WriteAllText($project, '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>')
    [IO.File]::WriteAllText((Join-Path $scratch.FullName 'Fixture.cs'), 'public sealed class Fixture {}')
    & dotnet restore $project -p:NuGetAudit=false > $null
    if ($LASTEXITCODE -ne 0) { throw 'Could not restore the signing test fixture.' }
    $unsigned = Join-Path $scratch.FullName 'unsigned'
    $fixtures = @{}
    foreach ($rid in 'win-x64', 'win-arm64') {
        $directory = [IO.Directory]::CreateDirectory((Join-Path $unsigned "unsigned-release-$rid")).FullName
        foreach ($product in $ReleaseProducts.Keys) {
            $output = Join-Path $scratch.FullName "build-$rid-$product"
            & dotnet build $project --no-restore -p:PlatformTarget=$($rid.Substring(4)) -p:AssemblyName=$product -p:Version=$version --output $output > $null
            if ($LASTEXITCODE -ne 0) { throw "Could not compile the $rid $product signing test fixture." }
            $application = Join-Path $output "$product.dll"
            $fixtures["$rid-$product"] = $application
            $asset = Get-ReleaseAssetName -Product $product -RuntimeIdentifier $rid -Tag "v$version"
            $zip = [IO.Compression.ZipFile]::Open((Join-Path $directory $asset), [IO.Compression.ZipArchiveMode]::Create)
            try {
                $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $application, "$product.exe")
                if ($product -cne 'sip-testing-tool') {
                    foreach ($name in @(Get-CommandLineReleaseFiles $product $rid | Select-Object -Skip 1)) {
                        $writer = [IO.StreamWriter]::new($zip.CreateEntry($name).Open())
                        try { $writer.Write("fixture content for $name") } finally { $writer.Dispose() }
                    }
                }
            } finally { $zip.Dispose() }
        }
    }

    $cases = @(
        @{ Scenario = 'missing-config'; Error = '*Missing signing configuration: SM_API_KEY*' }
        @{ Scenario = 'bad-thumbprint'; Error = '*40-digit hexadecimal thumbprint*' }
        @{ Scenario = 'bad-base64'; Error = '*not valid Base64*' }
        @{ Scenario = 'wrong-package'; Error = '*exactly the three unsigned win-arm64*' }
        @{ Scenario = 'missing-exe'; Error = '*Missing archive entries*' }
        @{ Scenario = 'extra-entry'; Error = '*Unexpected*archive entry*' }
        @{ Scenario = 'wrong-architecture'; Error = '*Expected a native win-arm64 PE executable*' }
        @{ Scenario = 'wrong-identity'; Error = '*Incorrect application identity*' }
        @{ Scenario = 'certsync-failed'; Error = '*certificate synchronization failed*' }
        @{ Scenario = 'missing-key'; Error = '*missing from the current user certificate store*' }
        @{ Scenario = 'sign-failed'; Error = '*signing or timestamping failed*'; SignCalls = 1 }
        @{ Scenario = 'verify-warning'; Error = '*signature or timestamp verification failed*exit 2*'; SignCalls = 1 }
        @{ Scenario = 'wrong-signer'; Error = '*Incorrect signer certificate*'; SignCalls = 1 }
        @{ Scenario = 'missing-timestamp'; Error = '*Missing Authenticode timestamp*'; SignCalls = 1 }
        @{ Scenario = 'tampered'; Error = '*valid embedded Authenticode signature*'; SignCalls = 1 }
        @{ Scenario = 'packaging-failed'; Error = '*CreateEntryFromFile*'; SignCalls = 1 }
        @{ Scenario = 'final-signature-failed'; Error = '*signature or timestamp verification failed*'; SignCalls = 1 }
        @{ Scenario = 'success'; SignCalls = 6 }
    )
    foreach ($case in $cases) {
        $fixture.Scenario = $case.Scenario
        $fixture.SignCalls.Clear()
        $fixture.VerifyCalls = 0
        $env:SM_HOST = 'https://clientauth.one.digicert.com'
        $env:SM_CODE_SIGNING_CERT_SHA1_HASH = $fixture.Thumbprint
        $env:SM_API_KEY = 'fixture api key'
        $env:SM_CLIENT_CERT_PASSWORD = 'fixture password'
        $env:SM_CLIENT_CERT_FILE_B64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($fixture.Credential))
        $inputPath = Join-Path $scratch.FullName "$($case.Scenario)-unsigned"
        $output = Join-Path $scratch.FullName "$($case.Scenario)-signed"
        Copy-Item -LiteralPath $unsigned -Destination $inputPath -Recurse
        $asset = Join-Path $inputPath "unsigned-release-win-arm64/SIP-Mock-Server_win-arm64_v$version.zip"
        switch ($case.Scenario) {
            'missing-config' { $env:SM_API_KEY = $null }
            'bad-thumbprint' { $env:SM_CODE_SIGNING_CERT_SHA1_HASH = 'bad hash' }
            'bad-base64' { $env:SM_CLIENT_CERT_FILE_B64 = 'not base64' }
            'wrong-package' { [IO.File]::Move($asset, (Join-Path (Split-Path $asset) 'unrelated.zip')) }
            { $_ -in 'missing-exe', 'extra-entry', 'wrong-architecture', 'wrong-identity' } {
                $zip = [IO.Compression.ZipFile]::Open($asset, [IO.Compression.ZipArchiveMode]::Update)
                try {
                    if ($_ -eq 'extra-entry') {
                        $zip.CreateEntry('../extra.exe').Open().Dispose()
                    } else {
                        $zip.GetEntry('sip-mock-server.exe').Delete()
                        $replacement = switch ($_) {
                            'wrong-architecture' { $fixtures['win-x64-sip-mock-server'] }
                            'wrong-identity' { $fixtures['win-arm64-sip-console'] }
                        }
                        if ($replacement) {
                            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $replacement, 'sip-mock-server.exe')
                        }
                    }
                } finally { $zip.Dispose() }
            }
        }
        $failed = $false
        try {
            $digests = & (Join-Path $PSScriptRoot 'SignWindowsRelease.ps1') -UnsignedDirectory $inputPath -OutputDirectory $output -Version $version -SignTool Invoke-FixtureSignTool 6>$null
        } catch {
            if (!$case.Error -or $_.Exception.Message -notlike $case.Error) { throw "Unexpected result for $($case.Scenario): $_" }
            $failed = $true
        }
        if ($failed -ne [bool]$case.Error -or (Test-Path -LiteralPath $output) -eq $failed -or $fixture.SignCalls.Count -ne [int]$case.SignCalls) {
            throw "Incorrect signing outcome for $($case.Scenario)."
        }
        if ($env:SM_CLIENT_CERT_FILE -or @(Get-ChildItem -LiteralPath $scratch.FullName -Filter 'sip-windows-signing-*').Count) {
            throw "Signing left temporary credentials or files after $($case.Scenario)."
        }
    }
    if ($digests.Count -ne 6 -or $fixture.VerifyCalls -ne 12 -or
        @(Compare-Object @($fixtures.Keys) @($fixture.SignCalls) -CaseSensitive).Count) {
        throw 'Expected one signature and two verifications for each of the six executables.'
    }
    foreach ($rid in 'win-x64', 'win-arm64') {
        foreach ($product in $ReleaseProducts.Keys) {
            $name = Get-ReleaseAssetName -Product $product -RuntimeIdentifier $rid -Tag "v$version"
            $path = Join-Path $output "release-$rid/$name"
            if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $digests[$name]) { throw "Incorrect signed ZIP digest for $name." }
            $zip = [IO.Compression.ZipFile]::OpenRead($path)
            try {
                foreach ($entry in $zip.Entries) {
                    $reader = [IO.StreamReader]::new($entry.Open())
                    try {
                        $content = $reader.ReadToEnd()
                        if ($entry.FullName -ceq "$product.exe") {
                            if (!$content.EndsWith($fixture.Marker)) { throw "Lost the signed executable in $name." }
                        } elseif ($content -cne "fixture content for $($entry.FullName)") {
                            throw "Changed the contents of $($entry.FullName) in $name."
                        }
                    } finally { $reader.Dispose() }
                }
            } finally { $zip.Dispose() }
        }
    }
    Write-Host "Verified $($cases.Count) offline Windows signing and packaging cases for x64 and ARM64."
} finally {
    $env:RUNNER_TEMP = $previousRunnerTemp
    $env:SM_HOST = $null
    $env:SM_CODE_SIGNING_CERT_SHA1_HASH = $null
    $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ($scratch.Parent.FullName -ine $temporaryRoot -or !$scratch.Name.StartsWith('sip-signing-tests-', [StringComparison]::Ordinal)) {
        throw 'The signing test scratch directory is outside the expected temporary location.'
    }
    $scratch.Delete($true)
}
