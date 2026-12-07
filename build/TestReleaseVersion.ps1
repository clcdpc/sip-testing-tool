$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
$repository = Split-Path -Parent $PSScriptRoot
$workflow = Get-Content -LiteralPath (Join-Path $repository '.github/workflows/release.yml') -Raw
$readOnly, $publication = $workflow -csplit '(?m)^  release:\r?$'
$static, $publish = $publication -csplit '(?m)^      - name: Publish with GitHub-native digests\r?$'
if ($readOnly -cnotmatch '(?m)^permissions:\r?\n  contents: read\r?$' -or $readOnly -cmatch '(?m)^ +permissions:') {
    throw 'Release builds and executable verification must inherit only contents: read.'
}
if ($static -cnotmatch '(?m)^    needs: \[version, build\]\r?$' -or $static -cmatch '(?m)^    if:' -or
    $static -cnotmatch '(?m)^    permissions:\r?\n      contents: write\r?$' -or
    [regex]::Matches($publication, '(?m)^ +permissions:').Count -ne 1) {
    throw 'Publication must require successful builds and use only contents: write.'
}
if ($readOnly -cnotmatch '(?s)run: xvfb-run --auto-servernum bash build/TestAppImage\.sh .*?\./build/TestCommandLineRelease\.ps1.*?uses: actions/upload-artifact@' -or
    $static -cnotmatch '(?s)uses: actions/download-artifact@.*?digest-mismatch: error.*?\./build/VerifyDesktopRelease\.ps1.*?\./build/VerifyCommandLineRelease\.ps1' -or
    $publication -cmatch 'TestAppImage\.sh|--appimage-extract|TestCommandLineRelease\.ps1') {
    throw 'Executable startup must precede artifact upload and publication must verify packages statically.'
}
if (($readOnly + $static) -cmatch 'GH_TOKEN|GITHUB_TOKEN|github\.token|secrets\.' -or
    $publish -cnotmatch '(?m)^          GH_TOKEN: \$\{\{ github\.token \}\}\r?$' -or
    $publish -cnotmatch '(?m)^        run: \./build/PublishGitHubRelease\.ps1 ') {
    throw 'The publication token must only be passed to the publication step.'
}
Write-Host 'Verified release workflow permissions, job dependencies and verification order.'

$cases = Get-Content -LiteralPath (Join-Path $repository 'tests/release-version-cases.json') -Raw | ConvertFrom-Json
foreach ($case in $cases) {
    foreach ($tag in @($false, $true)) {
        $inputVersion = if ($tag) { 'v' + $case.version } else { $case.version }
        $parsed = $null
        try { $parsed = Get-DesktopReleaseVersion -Version $inputVersion -Tag:$tag } catch {
            if ($case.valid) { throw }
        }
        if (($null -ne $parsed) -ne $case.valid) { throw "Unexpected version validation: $inputVersion" }
        if ($case.valid -and ($parsed.Version -cne $case.version -or $parsed.IsPrerelease -ne $case.prerelease)) {
            throw "Unexpected version classification: $inputVersion"
        }
    }
}
foreach ($invalidTag in @('2.1.2-beta.1', 'V2.1.2-beta.1', 'release-2.1.2-beta.1')) {
    $rejected = $false
    try { $null = Get-DesktopReleaseVersion -Version $invalidTag -Tag } catch { $rejected = $true }
    if (-not $rejected) { throw "Invalid release tag accepted: $invalidTag" }
}
foreach ($invalidVersion in @('65535.0.0', '1.65535.0-rc.1', '1.2.99999999999')) {
    $rejected = $false
    try { $null = Get-DesktopReleaseVersion -Version $invalidVersion -Build } catch { $rejected = $true }
    if (-not $rejected) { throw "Unrepresentable assembly version accepted: $invalidVersion" }
}

$project = Join-Path $repository 'src/sip-testing-tool/sip-testing-tool.csproj'
function Get-ProjectVersionProperties {
    param([string[]]$Properties = @())
    $result = & dotnet msbuild $project -nologo -target:GetAssemblyVersion -getProperty:Version,InformationalVersion @Properties
    if ($LASTEXITCODE -ne 0) { throw "Could not evaluate application version properties: $result" }
    ($result | Out-String | ConvertFrom-Json).Properties
}
$development = Get-ProjectVersionProperties
if ($development.Version -cne '0.0.0-dev' -or $development.InformationalVersion -cne '0.0.0-dev') {
    throw 'Ordinary local builds must default to the 0.0.0-dev informational version.'
}
$versions = @('0.0.0-dev', '3.0.0', '3.0.0-beta.5', '3.0.0-rc.1', '3.0.0-beta.10+build.001', '3.0.0+build.001')
function Assert-InvalidPackageFiles {
    param([string]$ValidDirectory, [string]$RuntimeIdentifier, [string]$Version)
    $package = @(Get-ChildItem -LiteralPath $ValidDirectory -File)
    if ($package.Count -ne 1 -or $package[0].Extension -eq '.sha256') { throw 'Packaging must produce exactly one package without a sidecar.' }
    $scenarios = @('missing', 'empty', 'malformed', 'wrong-name', 'extra-sidecar', 'extra-hidden-file')
    if ($RuntimeIdentifier -like 'win-*') { $scenarios += 'invalid-windows-exe' }
    foreach ($scenario in $scenarios) {
        $output = [IO.Directory]::CreateDirectory("$ValidDirectory-invalid-$scenario").FullName
        $asset = Join-Path $output $package[0].Name
        [IO.File]::Copy($package[0].FullName, $asset)
        switch ($scenario) {
            'missing' { [IO.File]::Delete($asset) }
            'empty' { [IO.File]::WriteAllText($asset, '') }
            'malformed' { [IO.File]::WriteAllText($asset, 'This is not an archive or AppImage.') }
            'invalid-windows-exe' {
                [IO.File]::Delete($asset)
                $zip = [IO.Compression.ZipFile]::Open($asset, [IO.Compression.ZipArchiveMode]::Create)
                try {
                    $stream = $zip.CreateEntry('sip-testing-tool.exe').Open()
                    try { $stream.WriteByte(1) } finally { $stream.Dispose() }
                } finally { $zip.Dispose() }
            }
            'wrong-name' { [IO.File]::Move($asset, (Join-Path $output 'incorrect-version.zip')) }
            'extra-sidecar' { [IO.File]::WriteAllText("$asset.sha256", 'obsolete checksum') }
            'extra-hidden-file' {
                $extra = Join-Path $output '.unexpected'
                [IO.File]::WriteAllText($extra, 'extra')
                if ($IsWindows) { [IO.File]::SetAttributes($extra, [IO.FileAttributes]::Hidden) }
            }
        }
        $rejected = $false
        try {
            & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -Directory $output -RuntimeIdentifier $RuntimeIdentifier -Version $Version
        } catch { $rejected = $true }
        if (-not $rejected) { throw "Accepted invalid $RuntimeIdentifier package: $scenario" }
    }
}
foreach ($profile in @('Windows-Zip', 'Windows-ARM64-Zip', 'Linux-AppImage', 'Linux-ARM64-AppImage', 'macOS-arm64', 'macOS-x64')) {
    $properties = Get-ProjectVersionProperties -Properties @('-p:Version=3.0.0-beta.5+build.001', "-p:PublishProfile=$profile")
    if ($properties.Version -cne '3.0.0-beta.5+build.001' -or $properties.InformationalVersion -cne $properties.Version) {
        throw "The $profile profile must retain the explicitly supplied application version."
    }
}

# Compile tiny versioned assemblies for the production verifier and packaging fixtures.
# No application publish, release tag, GitHub environment or network is needed.
$scratch = [IO.Directory]::CreateTempSubdirectory('sip-release-tests-')
try {
    $cliZip = Join-Path $scratch.FullName 'SIP-Console_win-x64_v3.0.0.zip'
    foreach ($case in @(
        @{ Entries = @('README.md'); Error = '*Missing archive entries*' },
        @{ Entries = @('README.md', 'README.md'); Error = '*duplicate archive entry*' },
        @{ Entries = @('sip-mock-server.exe'); Error = '*Unexpected*archive entry*' },
        @{ Entries = @('../sip-console.exe'); Error = '*Unexpected*archive entry*' }
    )) {
        $zip = [IO.Compression.ZipFile]::Open($cliZip, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in $case.Entries) {
                $stream = $zip.CreateEntry($name).Open()
                try { $stream.WriteByte(1) } finally { $stream.Dispose() }
            }
        } finally { $zip.Dispose() }
        $rejected = $false
        try {
            & (Join-Path $PSScriptRoot 'VerifyCommandLineRelease.ps1') -PackagePath $cliZip -Product sip-console -RuntimeIdentifier win-x64 -Version '3.0.0'
        } catch {
            if ($_.Exception.Message -notlike $case.Error) { throw }
            $rejected = $true
        } finally { [IO.File]::Delete($cliZip) }
        if (!$rejected) { throw "Accepted invalid console ZIP contents: $($case.Entries -join ', ')" }
    }

    $assemblies = @{}
    $armAssemblies = @{}
    foreach ($version in $versions) {
        $releaseVersion = Get-DesktopReleaseVersion -Version "v$version" -Tag
        $properties = Get-ProjectVersionProperties -Properties @("-p:Version=$($releaseVersion.Version)")
        if ($properties.Version -cne $version -or $properties.InformationalVersion -cne $version) {
            throw "MSBuild did not receive the complete tag-derived version: $version"
        }
        foreach ($includeRevision in @($false, $true)) {
            $informationalVersion = $properties.InformationalVersion
            if ($includeRevision) {
                $separator = if ($version.Contains('+')) { '.' } else { '+' }
                $informationalVersion += $separator + ('a' * 40)
            }
            $assembly = Join-Path $scratch.FullName "$version-$includeRevision.dll"
            $source = '[assembly: System.Reflection.AssemblyInformationalVersion("{0}")] public sealed class Fixture{1}{2} {{}}' -f $informationalVersion, $assemblies.Count, $includeRevision
            Add-Type -TypeDefinition $source -OutputAssembly $assembly -CompilerOptions '/platform:x64'
            $assemblies[$version] = $assembly
            & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -ApplicationPath $assembly -Version $version
            if ($includeRevision) {
                $armAssembly = Join-Path $scratch.FullName "$version-arm64.dll"
                Add-Type -TypeDefinition ($source.Replace('class Fixture', 'class ArmFixture')) -OutputAssembly $armAssembly -CompilerOptions '/platform:arm64'
                $armAssemblies[$version] = $armAssembly
            }
        }
    }
    $publish = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName 'publish')).FullName
    foreach ($rid in @('win-x64', 'win-arm64')) {
        $nativeAssemblies = if ($rid -eq 'win-arm64') { $armAssemblies } else { $assemblies }
        foreach ($version in $versions) {
            [IO.File]::Copy($nativeAssemblies[$version], (Join-Path $publish 'sip-testing-tool.exe'), $true)
            $output = Join-Path $scratch.FullName "$rid/$version"
            & (Join-Path $PSScriptRoot 'PackageDesktop.ps1') -RuntimeIdentifier $rid -PublishDirectory $publish -OutputDirectory $output -Version $version
            & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -Directory $output -RuntimeIdentifier $rid -Version $version
            Assert-InvalidPackageFiles -ValidDirectory $output -RuntimeIdentifier $rid -Version $version
        }
        $asset = Get-ReleaseAssetName -Product sip-testing-tool -RuntimeIdentifier $rid -Tag 'v3.0.0'
        & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -PackagePath (Join-Path $scratch.FullName "$rid/3.0.0/$asset") `
            -RuntimeIdentifier $rid -Version '3.0.0'
        $wrongRid = if ($rid -eq 'win-arm64') { 'win-x64' } else { 'win-arm64' }
        $output = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName "$rid/wrong-architecture")).FullName
        [IO.File]::Copy((Join-Path $scratch.FullName "$rid/3.0.0/SIP-Testing-Tool_${rid}_v3.0.0.zip"),
            (Join-Path $output "SIP-Testing-Tool_${wrongRid}_v3.0.0.zip"))
        $rejected = $false
        try {
            & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -Directory $output -RuntimeIdentifier $wrongRid -Version '3.0.0'
        } catch {
            if ($_.Exception.Message -notlike "*native $wrongRid PE*") { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw "Windows ZIP verification accepted $rid as $wrongRid." }
    }
    if ($IsWindows) {
        $output = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName 'wrong-windows-payload')).FullName
        $asset = Join-Path $output 'SIP-Testing-Tool_win-x64_v3.0.0.zip'
        $zip = [IO.Compression.ZipFile]::Open($asset, [IO.Compression.ZipArchiveMode]::Create)
        try {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $assemblies['3.0.0-beta.5'], 'sip-testing-tool.exe') | Out-Null
        } finally { $zip.Dispose() }
        $rejected = $false
        try {
            & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -Directory $output -RuntimeIdentifier win-x64 -Version '3.0.0'
        } catch {
            if ($_.Exception.Message -notlike '*informational version*') { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw 'Windows ZIP verification ignored its embedded version.' }
    }
    # Exercise the Linux runtime guard on every host, without publishing the app.
    $linuxPublish = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName 'linux-publish')).FullName
    $apphost = [byte[]]::new(20)
    [Text.Encoding]::ASCII.GetBytes("`u{007f}ELF").CopyTo($apphost, 0)
    $apphost[4] = 2
    $apphost[5] = 1
    $apphost[18] = 62
    $linuxConfig = '{"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}'
    $frameworkDependentConfig = '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}'
    $linuxFiles = @{
        'sip-testing-tool' = $apphost
        'sip-testing-tool.dll' = [IO.File]::ReadAllBytes($assemblies['0.0.0-dev'])
        'sip-testing-tool.deps.json' = '{"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/linux-x64"}}'
        'sip-testing-tool.runtimeconfig.json' = $linuxConfig
        'System.Private.CoreLib.dll' = 'runtime fixture'
        'libcoreclr.so' = $apphost
        'libclrjit.so' = $apphost
        'libhostfxr.so' = $apphost
        'libhostpolicy.so' = $apphost
        'libSkiaSharp.so' = $apphost
        'libHarfBuzzSharp.so' = $apphost
    }
    function Restore-LinuxPublishFixture {
        foreach ($file in $linuxFiles.GetEnumerator()) {
            $bytes = if ($file.Value -is [byte[]]) { $file.Value } else { [Text.Encoding]::UTF8.GetBytes($file.Value) }
            [IO.File]::WriteAllBytes((Join-Path $linuxPublish $file.Key), $bytes)
        }
    }
    foreach ($scenario in @('valid', 'framework-dependent', 'frameworks', 'wrong-runtime', 'non-native-apphost') + @($linuxFiles.Keys)) {
        Restore-LinuxPublishFixture
        $configPath = Join-Path $linuxPublish 'sip-testing-tool.runtimeconfig.json'
        switch ($scenario) {
            'framework-dependent' { [IO.File]::WriteAllText($configPath, $frameworkDependentConfig) }
            'frameworks' { [IO.File]::WriteAllText($configPath, $linuxConfig.Replace('includedFrameworks', 'frameworks')) }
            'wrong-runtime' { [IO.File]::WriteAllText($configPath, $linuxConfig.Replace('10.0', '9.0')) }
            'non-native-apphost' { [IO.File]::WriteAllText((Join-Path $linuxPublish 'sip-testing-tool'), "#!/bin/sh`nexit 0 # not a native apphost`n") }
            default {
                if ($scenario -ne 'valid') { [IO.File]::Delete((Join-Path $linuxPublish $scenario)) }
            }
        }
        $rejected = $false
        try {
            & (Join-Path $PSScriptRoot 'VerifyLinuxPublish.ps1') -Directory $linuxPublish -RuntimeIdentifier linux-x64
        } catch {
            if ($scenario -eq 'valid') { throw }
            $rejected = $true
        }
        if (-not $rejected -and $scenario -ne 'valid') { throw "Accepted invalid Linux publish output: $scenario" }
    }
    Restore-LinuxPublishFixture
    if ($IsLinux) {
        # The inert ELF prefix lets static verification run without a live tool download.
        $prefix = [byte[]]::new(128)
        $apphost.CopyTo($prefix, 0)
        ([byte[]](0x41, 0x49, 2)).CopyTo($prefix, 8)
        $prefix[40] = 64 # Section table offset.
        $prefix[58] = 64 # Section entry size.
        $prefix[60] = 1  # Section count.
        $appDir = Join-Path $scratch.FullName 'AppDir'
        $appBin = [IO.Directory]::CreateDirectory((Join-Path $appDir 'usr/bin')).FullName
        $launcherPath = Join-Path $appDir 'AppRun'
        $desktopPath = Join-Path $appDir 'sip-testing-tool.desktop'
        $launcher = @('#!/bin/sh', 'app_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)',
            'exec "$app_dir/usr/bin/sip-testing-tool" "$@"') -join [char]10
        $launcherProbe = Join-Path $scratch.FullName 'artifact-script-ran'
        [IO.File]::WriteAllText((Join-Path $appDir 'sip-testing-tool.png'), 'icon fixture')
        $squash = Join-Path $scratch.FullName 'fixture.squashfs'
        foreach ($scenario in @('valid', 'wrong-application-version', 'wrong-metadata-version', 'missing-runtime',
            'framework-dependent', 'dotnet-launcher', 'artifact-script', 'linked-runtime',
            'launcher-directory', 'desktop-directory', 'invalid-squashfs')) {
            Copy-Item -Path "$linuxPublish/*" -Destination $appBin -Force
            $version = '3.0.0-beta.10+build.001'
            $payloadVersion = if ($scenario -eq 'wrong-application-version') { '0.0.0-dev' } else { $version }
            $metadataVersion = if ($scenario -eq 'wrong-metadata-version') { '9.9.9' } else { $version }
            [IO.File]::Copy($assemblies[$payloadVersion], (Join-Path $appBin 'sip-testing-tool.dll'), $true)
            $launcherText = $launcher
            switch ($scenario) {
                'missing-runtime' { [IO.File]::Delete((Join-Path $appBin 'libcoreclr.so')) }
                'framework-dependent' {
                    [IO.File]::WriteAllText((Join-Path $appBin 'sip-testing-tool.runtimeconfig.json'), $frameworkDependentConfig)
                }
                'dotnet-launcher' {
                    $launcherText = $launcher.Replace('exec "$app_dir/usr/bin/sip-testing-tool" "$@"', 'exec dotnet "$app_dir/usr/bin/sip-testing-tool.dll" "$@"')
                }
                'artifact-script' {
                    $launcherText = @('#!/bin/sh', "printf ran > '$launcherProbe'") -join [char]10
                }
                'linked-runtime' {
                    $library = Join-Path $appBin 'libcoreclr.so'
                    [IO.File]::Delete($library)
                    [IO.File]::CreateSymbolicLink($library, (Join-Path $linuxPublish 'libcoreclr.so')) | Out-Null
                }
            }
            [IO.File]::WriteAllText($launcherPath, $launcherText + [char]10)
            [IO.File]::WriteAllLines($desktopPath, @('[Desktop Entry]',
                'Type=Application', 'Name=SIP Testing Tool', 'Exec=sip-testing-tool', 'Icon=sip-testing-tool',
                'Categories=Utility;Development;', 'Terminal=false', "X-AppImage-Version=$metadataVersion"))
            & chmod +x $launcherPath (Join-Path $appBin 'sip-testing-tool')
            if ($LASTEXITCODE -ne 0) { throw 'Could not set fixture executable modes.' }
            $metadataDirectory = switch ($scenario) {
                'launcher-directory' { $launcherPath }
                'desktop-directory' { $desktopPath }
            }
            if ($metadataDirectory) {
                [IO.File]::Delete($metadataDirectory)
                [IO.Directory]::CreateDirectory($metadataDirectory) | Out-Null
            }
            $output = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName $scenario)).FullName
            $asset = Join-Path $output "SIP-Testing-Tool_linux-x64_v$version.AppImage"
            if ($scenario -eq 'invalid-squashfs') {
                [IO.File]::WriteAllText($squash, 'hsqs-invalid-squashfs')
            } else {
                & mksquashfs $appDir $squash -noappend -no-progress -processors 1 > $null
                if ($LASTEXITCODE -ne 0) { throw 'Could not build the AppImage fixture payload.' }
            }
            [IO.File]::WriteAllBytes($asset, $prefix + [IO.File]::ReadAllBytes($squash))
            $expectedError = switch ($scenario) {
                'valid' { $null }
                'missing-runtime' { '*libcoreclr.so*' }
                'framework-dependent' { '*self-contained runtime configuration*' }
                'dotnet-launcher' { '*AppRun*' }
                'artifact-script' { '*AppRun*' }
                'linked-runtime' { '*Unexpected symbolic link*' }
                'launcher-directory' { 'Expected a regular AppImage file: AppRun' }
                'desktop-directory' { 'Expected a regular AppImage file: sip-testing-tool.desktop' }
                'invalid-squashfs' { '*SquashFS payload*' }
                default { '*version*' }
            }
            $rejected = $false
            try {
                & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -Directory $output -RuntimeIdentifier linux-x64 -Version $version
            } catch {
                if (-not $expectedError -or $_.Exception.Message -notlike $expectedError) { throw }
                $rejected = $true
            }
            if ($expectedError -and -not $rejected) { throw "Accepted an invalid Linux package: $scenario" }
            if (Test-Path -LiteralPath $launcherProbe) { throw 'Static verification ran the artifact launcher.' }
            if ($scenario -eq 'valid') { Assert-InvalidPackageFiles -ValidDirectory $output -RuntimeIdentifier linux-x64 -Version $version }
            if ($scenario -eq 'linked-runtime') { [IO.File]::Delete($library) }
            if ($metadataDirectory) { [IO.Directory]::Delete($metadataDirectory) }
        }
        # Change the AppImage runtime and its payload independently.
        $apphost[18] = 183
        $linuxFiles['sip-testing-tool.deps.json'] = $linuxFiles['sip-testing-tool.deps.json'].Replace('linux-x64', 'linux-arm64')
        Restore-LinuxPublishFixture
        $armOutput = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName 'linux-arm64')).FullName
        $armAsset = Join-Path $armOutput 'SIP-Testing-Tool_linux-arm64_v0.0.0-dev.AppImage'
        [IO.File]::WriteAllText($launcherPath, $launcher + [char]10)
        $desktop = (Get-Content -LiteralPath $desktopPath -Raw).Replace("X-AppImage-Version=$version", 'X-AppImage-Version=0.0.0-dev')
        [IO.File]::WriteAllText($desktopPath, $desktop)
        foreach ($wrongArchitecture in @('', 'AppImage runtime', 'sip-testing-tool', 'libcoreclr.so', 'libSkiaSharp.so')) {
            Copy-Item -Path "$linuxPublish/*" -Destination $appBin -Force
            & chmod +x (Join-Path $appBin 'sip-testing-tool')
            $prefix[18] = if ($wrongArchitecture -eq 'AppImage runtime') { 62 } else { 183 }
            if ($wrongArchitecture -and $wrongArchitecture -ne 'AppImage runtime') {
                $wrongHeader = [byte[]]$apphost.Clone()
                $wrongHeader[18] = 62
                [IO.File]::WriteAllBytes((Join-Path $appBin $wrongArchitecture), $wrongHeader)
            }
            & mksquashfs $appDir $squash -noappend -no-progress -processors 1 > $null
            if ($LASTEXITCODE -ne 0) { throw 'Could not build the ARM64 AppImage fixture payload.' }
            [IO.File]::WriteAllBytes($armAsset, $prefix + [IO.File]::ReadAllBytes($squash))
            $rejected = $false
            try {
                & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -Directory $armOutput -RuntimeIdentifier linux-arm64 -Version '0.0.0-dev'
            } catch {
                if (!$wrongArchitecture -or $_.Exception.Message -notlike "*native linux-arm64 ELF architecture: $wrongArchitecture") { throw }
                $rejected = $true
            }
            if ($wrongArchitecture -and !$rejected) { throw "Accepted x64 $wrongArchitecture in a Linux ARM64 package." }
        }
        & bash (Join-Path $PSScriptRoot 'TestAppImagePackaging.sh')
        if ($LASTEXITCODE -ne 0) { throw 'AppImage packaging prerequisite and cache tests failed.' }
    }
    # Every platform must reject a packaging version different from the compiled payload,
    # before invoking platform-specific packaging tools or writing a download.
    [IO.File]::Copy($assemblies['3.0.0-beta.5'], (Join-Path $publish 'sip-testing-tool.exe'), $true)
    [IO.File]::Copy($assemblies['3.0.0-beta.5'], (Join-Path $publish 'sip-testing-tool.dll'), $true)
    foreach ($rid in $DesktopReleaseExtensions.Keys) {
        $rejected = $false
        try {
            & (Join-Path $PSScriptRoot 'PackageDesktop.ps1') -RuntimeIdentifier $rid -PublishDirectory $publish -OutputDirectory (Join-Path $scratch.FullName "mismatch-$rid") -Version '3.0.0-beta.6'
        } catch {
            if ($_.Exception.Message -notlike '*informational version*') { throw }
            $rejected = $true
        }
        if (-not $rejected) { throw "Packaging accepted an application version mismatch: $rid" }
    }
    foreach ($expected in @('3.0.0', '3.0.0-beta.10', '3.0.0-beta.10+build.002')) {
        $rejected = $false
        try {
            & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -ApplicationPath $assemblies['3.0.0-beta.10+build.001'] -Version $expected
        } catch { $rejected = $true }
        if (-not $rejected) { throw "Application verification ignored a prerelease or metadata mismatch: $expected" }
    }
    # Portable fixtures exercise architecture, runtime and embedded version rejection.
    # Mac jobs verify real ditto archives and code signatures after publishing instead.
    if (-not $IsMacOS) {
        foreach ($rid in @('osx-arm64', 'osx-x64')) {
            foreach ($version in @('0.0.0-dev', '3.0.0', '3.0.0-beta.5', '3.0.0-beta.10+build.001')) {
                foreach ($scenario in @('valid', 'wrong-cpu', 'missing-helper', 'wrong-helper-cpu', 'missing-runtime', 'wrong-bundle-version', 'wrong-application-version')) {
                    $output = [IO.Directory]::CreateDirectory((Join-Path $scratch.FullName "$rid/$version/$scenario")).FullName
                    $asset = Join-Path $output "SIP-Testing-Tool_${rid}_v$version.zip"
                    $cpu = if (($rid -eq 'osx-arm64') -xor ($scenario -eq 'wrong-cpu')) { 0x0c } else { 0x07 }
                    $helperCpu = if (($rid -eq 'osx-arm64') -xor ($scenario -eq 'wrong-helper-cpu')) { 0x0c } else { 0x07 }
                    $bundleVersion = if ($scenario -eq 'wrong-bundle-version') { '9.9.9' } else { ($version -split '[-+]', 2)[0] }
                    $files = @{
                        'Info.plist' = (Get-Content -LiteralPath (Join-Path $repository 'src/sip-testing-tool/Properties/macOS/Info.plist') -Raw).Replace('__APP_VERSION__', $bundleVersion)
                        'MacOS/sip-testing-tool' = [byte[]]@(0xcf, 0xfa, 0xed, 0xfe, $cpu, 0, 0, 1)
                        'MacOS/sip-update-files' = [byte[]]@(0xcf, 0xfa, 0xed, 0xfe, $helperCpu, 0, 0, 1)
                        'Resources/app.icns' = 'icon fixture'
                        'Resources/sip-testing-tool.dll' = [IO.File]::ReadAllBytes($assemblies[$version])
                        'Resources/System.Private.CoreLib.dll' = 'runtime fixture'
                        'Resources/sip-testing-tool.runtimeconfig.json' = '{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}'
                        'Frameworks/libcoreclr.dylib' = 'runtime fixture'
                        'Frameworks/libhostfxr.dylib' = 'runtime fixture'
                        'Frameworks/libhostpolicy.dylib' = 'runtime fixture'
                        '_CodeSignature/CodeResources' = 'signature fixture'
                    }
                    if ($scenario -eq 'missing-runtime') { $files.Remove('Resources/System.Private.CoreLib.dll') }
                    if ($scenario -eq 'missing-helper') { $files.Remove('MacOS/sip-update-files') }
                    if ($scenario -eq 'wrong-application-version') {
                        $different = if ($version -eq '0.0.0-dev') { '3.0.0' } else { '0.0.0-dev' }
                        $files['Resources/sip-testing-tool.dll'] = [IO.File]::ReadAllBytes($assemblies[$different])
                    }
                    $zip = [IO.Compression.ZipFile]::Open($asset, [IO.Compression.ZipArchiveMode]::Create)
                    try {
                        foreach ($file in $files.GetEnumerator()) {
                            $stream = $zip.CreateEntry('SIP Testing Tool.app/Contents/' + $file.Key).Open()
                            try {
                                $bytes = if ($file.Value -is [byte[]]) { $file.Value } else { [Text.Encoding]::UTF8.GetBytes($file.Value) }
                                $stream.Write($bytes, 0, $bytes.Length)
                            } finally { $stream.Dispose() }
                        }
                    } finally { $zip.Dispose() }
                    $rejected = $false
                    try {
                        & (Join-Path $PSScriptRoot 'VerifyDesktopRelease.ps1') -Directory $output -RuntimeIdentifier $rid -Version $version
                    } catch {
                        if ($scenario -eq 'valid') { throw }
                        $rejected = $true
                    }
                    if (-not $rejected -and $scenario -ne 'valid') { throw "Accepted invalid macOS release: $rid/$version/$scenario" }
                    if ($scenario -eq 'valid') { Assert-InvalidPackageFiles -ValidDirectory $output -RuntimeIdentifier $rid -Version $version }
                }
            }
        }
    }
} finally {
    $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $scratch.FullName.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -or
        -not $scratch.Name.StartsWith('sip-release-tests-', [StringComparison]::Ordinal)) {
        throw 'The test scratch directory is outside the expected temporary location.'
    }
    $scratch.Delete($true)
}
& (Join-Path $PSScriptRoot 'TestClickOncePublish.ps1')
& (Join-Path $PSScriptRoot 'TestGitHubRelease.ps1')
Write-Host "Verified $($cases.Count) version cases, tag-to-MSBuild injection, development defaults, all release profiles, embedded versions, and single-package outputs."
