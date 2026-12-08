#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$UnsignedDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$SignTool
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')

function Expand-VerifiedWindowsApplication($Package, [string]$Application) {
    $parameters = @{ PackagePath = $Package.Path; RuntimeIdentifier = $Package.Rid; Version = $Version }
    if ($Package.Product -ceq 'sip-testing-tool') {
        & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') @parameters
    } else {
        & (Join-Path $PSScriptRoot 'VerifyCommandLineRelease.ps1') @parameters -Product $Package.Product
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($Package.Path)
    try {
        $entry = $zip.GetEntry("$($Package.Product).exe")
        if ((($entry.ExternalAttributes -shr 16) -band 0xf000) -notin 0, 0x8000) {
            throw "Expected a regular executable ZIP entry in $($Package.Name)."
        }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $Application)
    } finally { $zip.Dispose() }
    $identity = [Diagnostics.FileVersionInfo]::GetVersionInfo($Application)
    if ($identity.OriginalFilename -cne "$($Package.Product).dll") {
        throw "Incorrect application identity in $($Package.Name)."
    }
    if ($identity.FileVersion -cne (($Version -split '[-+]', 2)[0] + '.0')) {
        throw "Incorrect Windows file version in $($Package.Name)."
    }
}

function Assert-WindowsReleaseSignature([string]$Application, [string]$Name) {
    & $SignTool verify /pa /all /tw /v $Application > $null
    if ($LASTEXITCODE -ne 0) {
        throw "SignTool signature or timestamp verification failed for $Name (exit $LASTEXITCODE)."
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $Application
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode') {
        throw "Expected a valid embedded Authenticode signature for $Name."
    }
    if ($signature.SignerCertificate.Thumbprint -ne $thumbprint) {
        throw "Incorrect signer certificate for $Name."
    }
    if (!$signature.TimeStamperCertificate) { throw "Missing Authenticode timestamp for $Name." }
}

if (!$IsWindows) { throw 'Windows release signing requires Windows.' }
$null = Get-DesktopReleaseVersion -Version $Version -Build
$scratch = $null
try {
    foreach ($name in 'RUNNER_TEMP', 'SM_HOST', 'SM_API_KEY', 'SM_CLIENT_CERT_FILE_B64', 'SM_CLIENT_CERT_PASSWORD', 'SM_CODE_SIGNING_CERT_SHA1_HASH') {
        if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) {
            throw "Missing signing configuration: $name"
        }
    }
    if ($env:SM_HOST -ne 'https://clientauth.one.digicert.com') {
        throw 'SM_HOST must be https://clientauth.one.digicert.com.'
    }
    $thumbprint = $env:SM_CODE_SIGNING_CERT_SHA1_HASH
    if ($thumbprint -notmatch '\A[0-9a-fA-F]{40}\z') { throw 'SM_CODE_SIGNING_CERT_SHA1_HASH must be a 40-digit hexadecimal thumbprint.' }
    if (!(Get-Command smctl.exe -ErrorAction SilentlyContinue)) { throw 'DigiCert smctl.exe is missing after tool installation.' }

    $temporaryRoot = (Get-Item -LiteralPath $env:RUNNER_TEMP).FullName
    $scratch = [IO.Directory]::CreateDirectory((Join-Path $temporaryRoot ("sip-windows-signing-" + [Guid]::NewGuid().ToString('N'))))
    $staging = Join-Path $scratch.FullName 'verified-packages'
    $output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
    if (Test-Path -LiteralPath $output) { throw 'Use a new output directory for signed release packages.' }

    # Preflight the entire input set before requesting any signatures.
    $rids = @('win-x64', 'win-arm64')
    $expected = @($rids | ForEach-Object { "unsigned-release-$_" })
    $platforms = @(Get-ChildItem -LiteralPath $UnsignedDirectory -Force)
    if ($platforms.Count -ne $expected.Count -or
        @($platforms | Where-Object { !$_.PSIsContainer -or $_.Name -cnotin $expected -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }).Count) {
        throw 'Expected exactly the unsigned Windows x64 and ARM64 workflow artifacts.'
    }
    $packages = @(foreach ($rid in $rids) {
        $inputPath = Join-Path $UnsignedDirectory "unsigned-release-$rid"
        $names = @(Get-ReleaseAssetNames -Tag "v$Version" -RuntimeIdentifier $rid)
        $files = @(Get-ChildItem -LiteralPath $inputPath -Force)
        if ($files.Count -ne $names.Count -or
            @($files | Where-Object { $_.PSIsContainer -or $_.Name -cnotin $names -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }).Count) {
            throw "Expected exactly the three unsigned $rid application packages."
        }
        $destination = [IO.Directory]::CreateDirectory((Join-Path $staging "release-$rid")).FullName
        foreach ($product in $ReleaseProducts.Keys) {
            $name = Get-ReleaseAssetName -Product $product -RuntimeIdentifier $rid -Tag "v$Version"
            $archive = Join-Path $destination $name
            [IO.File]::Copy((Join-Path $inputPath $name), $archive)
            $folder = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName "$rid-$product")).FullName
            $application = Join-Path $folder "$product.exe"
            $package = @{ Name = $name; Path = $archive; Product = $product; Rid = $rid; Application = $application }
            Expand-VerifiedWindowsApplication $package $application
            if ((Get-AuthenticodeSignature -LiteralPath $application).Status -ne 'NotSigned') {
                throw "Expected an unsigned executable in $name."
            }
            $package
        }
    })

    $env:SM_CLIENT_CERT_FILE = Join-Path $scratch.FullName 'client-auth.p12'
    try {
        [IO.File]::WriteAllBytes($env:SM_CLIENT_CERT_FILE, [Convert]::FromBase64String($env:SM_CLIENT_CERT_FILE_B64))
    } catch [FormatException] { throw 'SM_CLIENT_CERT_FILE_B64 is not valid Base64.' }
    $env:SM_CLIENT_CERT_FILE_B64 = $null
    # The Windows client installer registers the KSP. Synchronize for this runner user.
    & smctl.exe windows certsync *> $null
    if ($LASTEXITCODE -ne 0) {
        throw "DigiCert certificate synchronization failed (exit $LASTEXITCODE). Check KeyLocker authentication, keypair access, and the DigiCert setup logs."
    }
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumbprint" -ErrorAction SilentlyContinue
    if (!$certificate -or !$certificate.HasPrivateKey) {
        throw 'The configured signing certificate is missing from the current user certificate store or has no associated private key. Check the configured thumbprint and DigiCert KSP setup.'
    }
    Write-Host 'Synchronized the configured KeyLocker code-signing certificate.'

    $digests = @{}
    foreach ($package in $packages) {
        $application = $package.Application
        & $SignTool sign /sha1 $thumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $application *> $null
        if ($LASTEXITCODE -ne 0) { throw "SignTool signing or timestamping failed for $($package.Name) (exit $LASTEXITCODE)." }
        Assert-WindowsReleaseSignature $application $package.Name
        $zip = [IO.Compression.ZipFile]::Open($package.Path, [IO.Compression.ZipArchiveMode]::Update)
        try {
            $entry = [IO.Path]::GetFileName($application)
            $zip.GetEntry($entry).Delete()
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $application, $entry, [IO.Compression.CompressionLevel]::SmallestSize)
        } finally { $zip.Dispose() }
        [IO.File]::Delete($application)
        Expand-VerifiedWindowsApplication $package $application
        Assert-WindowsReleaseSignature $application $package.Name
        $digests[$package.Name] = (Get-FileHash -LiteralPath $package.Path -Algorithm SHA256).Hash
        Write-Host "Verified the signed and timestamped executable in $($package.Name)."
    }
    [IO.Directory]::Move($staging, $output)
    $digests
} finally {
    $env:SM_CLIENT_CERT_FILE = $null
    $env:SM_CLIENT_CERT_FILE_B64 = $null
    $env:SM_CLIENT_CERT_PASSWORD = $null
    $env:SM_API_KEY = $null
    if ($scratch) {
        if ($scratch.Parent.FullName -cne $temporaryRoot -or !$scratch.Name.StartsWith('sip-windows-signing-', [StringComparison]::Ordinal)) {
            throw 'The Windows signing scratch directory is outside the expected temporary location.'
        }
        $scratch.Delete($true)
    }
}
