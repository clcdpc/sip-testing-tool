#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if (!$IsWindows -or !$env:RUNNER_TEMP -or !$env:GITHUB_PATH) {
    throw 'DigiCert Windows tools setup requires a Windows Actions runner with RUNNER_TEMP and GITHUB_PATH.'
}
$pin = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'DigiCertWindowsInstaller.psd1')
if ($pin.Sha256 -isnot [string] -or $pin.Sha256 -notmatch '\A[0-9a-fA-F]{64}\z') {
    throw 'The DigiCert Windows MSI pin must specify a 64-digit SHA-256 digest.'
}

$msi = Join-Path $env:RUNNER_TEMP ("sip-digicert-" + [guid]::NewGuid().ToString('N') + '.msi')
$toolsDirectory = Join-Path $env:RUNNER_TEMP 'sip-digicert-tools'
try {
    Invoke-WebRequest -Uri $pin.Url -MaximumRedirection 0 -TimeoutSec 60 -OperationTimeoutSeconds 60 -OutFile $msi
    if ((Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash -ine $pin.Sha256) {
        throw "DigiCert Windows MSI SHA-256 mismatch for reviewed version $($pin.Version). Review the installer pin before retrying."
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $msi
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or !$signature.SignerCertificate) {
        throw 'The DigiCert Windows MSI must have a valid embedded Authenticode signature.'
    }
    if ($signature.SignerCertificate.Thumbprint -ine $pin.PublisherThumbprint) {
        throw 'The DigiCert Windows MSI signer does not match the reviewed DigiCert, Inc. publisher certificate.'
    }

    $msiexec = Join-Path $env:SystemRoot 'System32/msiexec.exe'
    $arguments = '/i "{0}" /qn /norestart INSTALLDIR="{1}"' -f $msi, $toolsDirectory
    $process = Start-Process -FilePath $msiexec -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "DigiCert Windows MSI installation failed (exit $($process.ExitCode))." }

    if (!(Test-Path -LiteralPath (Join-Path $toolsDirectory 'smctl.exe') -PathType Leaf)) {
        throw 'DigiCert smctl.exe is missing after installation.'
    }
    $providers = & certutil.exe -csplist
    if ($LASTEXITCODE -ne 0 -or !($providers | Select-String -SimpleMatch 'DigiCert Software Trust Manager KSP' -Quiet)) {
        throw 'The DigiCert Key Storage Provider is missing after installation.'
    }
    Add-Content -LiteralPath $env:GITHUB_PATH -Value $toolsDirectory -Encoding utf8
    Write-Host "Installed verified DigiCert Windows tools $($pin.Version) with its KSP."
} finally {
    [IO.File]::Delete($msi)
}
