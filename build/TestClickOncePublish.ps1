param(
    [string]$PublishDirectory,
    [string]$Version
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
$project = Join-Path $PSScriptRoot '../src/sip-testing-tool/sip-testing-tool.csproj'
$properties = 'Version,InformationalVersion,ApplicationVersion,ApplicationRevision,IsRevisionIncremented,SignManifests'

function Get-ClickOnceProperties {
    $result = & dotnet msbuild $project -nologo -p:PublishProfile=ClickOnceProfile -t:GetAssemblyVersion "-getProperty:$properties" @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($result | Out-String) }
    ($result | Out-String | ConvertFrom-Json).Properties
}

function Assert-ClickOnceProperties($result, [string]$expected) {
    if ($result.Version -cne $expected -or $result.InformationalVersion -cne $expected -or
        $result.ApplicationVersion -cne "$expected.0" -or $result.ApplicationRevision -cne '0' -or
        $result.IsRevisionIncremented -ine 'False' -or $result.SignManifests -ine 'True') {
        throw "Unexpected ClickOnce properties for ${expected}: $($result | ConvertTo-Json -Compress)"
    }
}

foreach ($stable in @('3.0.0', '3.0.1', '3.0.2', '3.1.0', '4.0.0', '65534.65534.65534')) {
    Assert-ClickOnceProperties (Get-ClickOnceProperties "-p:Version=$stable") $stable
}

$originalVersion = $env:Version
try {
    $env:Version = '3.1.0'
    Assert-ClickOnceProperties (Get-ClickOnceProperties) '3.1.0'
    $env:Version = $null
    $invalid = @(
        @{ Properties = @(); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=0.0.0-dev'); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=3.0.0-beta.1'); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=3.0.0-rc.1'); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=3.0.0+build'); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=03.0.0'); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=3.0'); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=3.0.1.0'); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=100000.0.0'); Error = 'requires an explicit stable' }
        @{ Properties = @('-p:Version=3.65535.0'); Error = 'must be between 0 and 65534' }
        @{ Properties = @('-p:Version=3.0.1', '-p:ApplicationVersion=3.0.2.0'); Error = 'ApplicationVersion must be Version' }
        @{ Properties = @('-p:Version=3.0.1', '-p:ApplicationVersion=3.0.1.*'); Error = 'ApplicationVersion must be Version' }
        @{ Properties = @('-p:Version=3.0.1', '-p:ApplicationRevision=1'); Error = 'ApplicationVersion must be Version' }
        @{ Properties = @('-p:Version=3.0.1', '-p:IsRevisionIncremented=true'); Error = 'ApplicationVersion must be Version' }
        @{ Properties = @('-p:Version=3.0.1', '-p:InformationalVersion=3.0.2'); Error = 'InformationalVersion must match Version' }
        @{ Properties = @('-p:Version=3.0.1', '-p:IncludeSourceRevisionInInformationalVersion=true'); Error = 'InformationalVersion must match Version' }
    )
    foreach ($case in $invalid) {
        $failure = ''
        $inputs = $case.Properties
        try { $null = Get-ClickOnceProperties @inputs } catch { $failure = $_.Exception.Message }
        if (!$failure.Contains($case.Error)) { throw "Expected ClickOnce to reject $($case.Properties): $failure" }
    }
} finally {
    $env:Version = $originalVersion
}
$buildAttributes = & dotnet msbuild $project -nologo -p:PublishProfile=ClickOnceProfile -p:Version=3.0.1 -t:GetAssemblyAttributes -getItem:AssemblyAttribute
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the ClickOnce assembly attributes.' }
$marker = ($buildAttributes | Out-String | ConvertFrom-Json).Items.AssemblyAttribute | Where-Object {
    $_.Identity -eq 'System.Reflection.AssemblyMetadata' -and $_._Parameter1 -ceq 'Distribution' -and $_._Parameter2 -ceq 'ClickOnce'
}
if (!$marker) { throw 'The ClickOnce profile must embed the ClickOnce distribution marker.' }
Write-Host 'Verified stable ClickOnce version mapping, signing defaults and invalid or conflicting inputs.'

if (!$PublishDirectory) { return }
if (!$Version) { throw 'Supply -Version when verifying a ClickOnce publish directory.' }

$deploymentPath = Join-Path $PublishDirectory 'sip-testing-tool.application'
$deployment = ([xml](Get-Content -LiteralPath $deploymentPath -Raw)).DocumentElement
$identity = $deployment.assemblyIdentity
if ($identity.name -cne 'sip-testing-tool.application' -or $identity.version -cne "$Version.0" -or
    $identity.processorArchitecture -cne 'msil' -or $identity.language -cne 'neutral') {
    throw "Unexpected deployment identity: $($identity.OuterXml)"
}
if ($deployment.description.publisher -cne 'Central Library Consortium' -or
    $deployment.deployment.install -cne 'true' -or $deployment.deployment.mapFileExtensions -cne 'true' -or
    $deployment.deployment.deploymentProvider.codebase -cne 'https://siptool.clcohio.org/sip-testing-tool.application' -or
    $null -eq $deployment.SelectSingleNode(".//*[local-name()='beforeApplicationStartup']")) {
    throw 'Unexpected ClickOnce publisher, deployment provider or launch-time update settings.'
}

$entry = $deployment.dependency.dependentAssembly
$versionDirectory = 'Application Files/sip-testing-tool_' + $Version.Replace('.', '_') + '_0'
if ($entry.codebase.Replace('\', '/') -cne "$versionDirectory/sip-testing-tool.dll.manifest" -or
    $entry.assemblyIdentity.name -cne 'sip-testing-tool.exe' -or $entry.assemblyIdentity.version -cne "$Version.0" -or
    $entry.assemblyIdentity.processorArchitecture -cne 'msil') {
    throw 'Unexpected application manifest identity or deployment path.'
}

$applicationDirectory = Join-Path $PublishDirectory $versionDirectory
$application = ([xml](Get-Content -LiteralPath (Join-Path $applicationDirectory 'sip-testing-tool.dll.manifest') -Raw)).DocumentElement
if ($application.assemblyIdentity.version -cne "$Version.0" -or
    $application.assemblyIdentity.processorArchitecture -cne 'msil' -or
    $application.entryPoint.commandLine.file -cne 'Launcher.exe') {
    throw 'Unexpected ClickOnce application manifest version, architecture or launcher.'
}
$files = @($application.file | ForEach-Object name)
$files += @($application.dependency.dependentAssembly | ForEach-Object codebase)
foreach ($file in @('Launcher.exe', 'sip-testing-tool.exe', 'sip-testing-tool.dll', 'sip-testing-tool.runtimeconfig.json', 'sip-testing-tool.deps.json',
                    'Avalonia.Base.dll', 'Avalonia.Win32.dll', 'av_libglesv2.dll', 'libSkiaSharp.dll', 'libHarfBuzzSharp.dll')) {
    if ($files -cnotcontains $file -or !(Test-Path -LiteralPath (Join-Path $applicationDirectory "$file.deploy") -PathType Leaf)) {
        throw "ClickOnce payload is missing $file or its manifest reference."
    }
}
$runtime = (Get-Content -LiteralPath (Join-Path $applicationDirectory 'sip-testing-tool.runtimeconfig.json.deploy') -Raw |
    ConvertFrom-Json).runtimeOptions
if ($runtime.tfm -cne 'net10.0' -or $runtime.framework.name -cne 'Microsoft.NETCore.App' -or $files -contains 'coreclr.dll') {
    throw 'ClickOnce must use the installed .NET 10 runtime.'
}
$assembly = Join-Path $applicationDirectory 'sip-testing-tool.dll.deploy'
Assert-DesktopApplicationVersion -ApplicationPath $assembly -Version $Version
if ($IsWindows -and [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion -cne $Version) {
    throw 'ClickOnce assembly informational version must be the exact three-component release version.'
}
Write-Host "Verified the generated $Version.0 ClickOnce manifests, launch-time updates and framework-dependent Avalonia payload."
