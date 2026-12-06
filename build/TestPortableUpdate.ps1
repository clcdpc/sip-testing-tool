param(
    [Parameter(Mandatory)][ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64')][string]$RuntimeIdentifier,
    [Parameter(Mandatory)][string]$PublishProfile
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
$info = dotnet --info | Out-String
if ($info -notmatch "(?m)^\s*RID:\s+$RuntimeIdentifier\s*$") {
    throw "Run the update test with the native $RuntimeIdentifier .NET SDK."
}
$project = Join-Path $PSScriptRoot '../src/sip-testing-tool/sip-testing-tool.csproj'
$fixture = Join-Path $PSScriptRoot '../tests/desktop-update-fixture/DesktopUpdateFixture.targets'
$scratch = [IO.Directory]::CreateTempSubdirectory("sip-update-$RuntimeIdentifier-")
$extension = $DesktopReleaseExtensions[$RuntimeIdentifier]
$oldVersion = '0.0.0-0'
$newVersion = '0.0.0-dev'
$process = $null
$result = $null
try {
    foreach ($version in @($oldVersion, $newVersion)) {
        $packageDir = Join-Path $scratch.FullName $version
        $publishOptions = @(
            "-p:PublishProfile=$PublishProfile", "-p:Version=$version", "-p:CustomAfterMicrosoftCommonTargets=$fixture",
            "-p:SipArtifactsDirectory=$packageDir", '--artifacts-path', (Join-Path $packageDir 'build'),
            '--output', (Join-Path $packageDir 'release')
        )
        dotnet publish $project --configuration Release @publishOptions
        & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -Directory (Join-Path $packageDir 'release') -RuntimeIdentifier $RuntimeIdentifier -Version $version
    }
    $oldPackage = Join-Path $scratch.FullName "$oldVersion/release/SIP-Testing-Tool_${RuntimeIdentifier}_v$oldVersion.$extension"
    $newPackage = Join-Path $scratch.FullName "$newVersion/release/SIP-Testing-Tool_${RuntimeIdentifier}_v$newVersion.$extension"
    $installed = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName 'installed')).FullName
    if ($IsWindows) {
        [IO.Compression.ZipFile]::ExtractToDirectory($oldPackage, $installed)
        [IO.Compression.ZipFile]::ExtractToDirectory($newPackage, (Join-Path $scratch.FullName 'replacement'))
        $application = Join-Path $installed 'SIP Tool.exe'
        [IO.File]::Move((Join-Path $installed 'sip-testing-tool.exe'), $application)
        $expectedFile = Join-Path $scratch.FullName 'replacement/sip-testing-tool.exe'
        $packaging = 'DotNetSingleFile'
    } else {
        $application = Join-Path $installed 'SIP Tool.AppImage'
        Copy-Item -LiteralPath $oldPackage -Destination $application
        chmod +x -- $application
        $expectedFile = $newPackage
        $packaging = 'LinuxAppImage'
    }
    $report = Join-Path $scratch.FullName 'original.txt'
    $relaunch = Join-Path $scratch.FullName 'relaunched.txt'
    [IO.File]::WriteAllText([IO.Path]::ChangeExtension($relaunch, '.settings.json'), '{"checkUpdatesOnStartup":false,"connectOnStartup":false}')
    $start = [Diagnostics.ProcessStartInfo]::new($application)
    $start.WorkingDirectory = $installed
    $start.ArgumentList.Add($newPackage)
    $start.ArgumentList.Add($report)
    $start.Environment['SIP_PORTABLE_UPDATE_REPORT'] = $relaunch
    if ($IsLinux) { $start.Environment['APPIMAGE_EXTRACT_AND_RUN'] = '1' }
    $process = [Diagnostics.Process]::Start($start)
    if (!$process.WaitForExit(90000) -or $process.ExitCode -ne 0 -or
        ![IO.File]::Exists($report) -or [IO.File]::ReadAllText($report) -cnotmatch '^\d+:0$') {
        $details = if ([IO.File]::Exists($report)) { [IO.File]::ReadAllText($report) }
        throw "The running $RuntimeIdentifier app did not exit cleanly to install its update. $details"
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        Start-Sleep -Milliseconds 250
        $result = if ([IO.File]::Exists($relaunch)) { [IO.File]::ReadAllText($relaunch) }
    } until ($result -or [DateTime]::UtcNow -gt $deadline)
    if ($result -cnotmatch "^\d+:${RuntimeIdentifier}:0\.0\.0-dev:$packaging$" -or
        (Get-FileHash -LiteralPath $application).Hash -cne (Get-FileHash -LiteralPath $expectedFile).Hash) {
        throw "The $RuntimeIdentifier updater did not replace and relaunch the installed package. Relaunch report: $result"
    }
    Write-Host "Verified $RuntimeIdentifier installation and native Avalonia relaunch from a SHA-256-verified local update."
} finally {
    if ($process) {
        if (!$process.HasExited) { $process.Kill($true) }
        $process.Dispose()
    }
    if ($result -cmatch '^(\d+):') {
        $restarted = Get-Process -Id ([int]$Matches[1]) -ErrorAction SilentlyContinue
        if ($restarted) { $null = $restarted.WaitForExit(5000) }
    }
    $temporaryRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) + [IO.Path]::DirectorySeparatorChar
    if (!$scratch.FullName.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -or
        !$scratch.Name.StartsWith("sip-update-$RuntimeIdentifier-", [StringComparison]::Ordinal)) {
        throw 'The update fixture is outside the expected temporary location.'
    }
    $scratch.Delete($true)
}
