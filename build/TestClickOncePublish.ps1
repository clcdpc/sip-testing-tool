param(
    [string]$PublishDirectory,
    [string]$Version,
    [string]$MSBuildPath = 'msbuild',
    [switch]$VerifyPublishing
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

function Assert-ClickOnceProperties($result, [string]$expected, [string]$revision = '0') {
    if ($result.Version -cne $expected -or $result.InformationalVersion -cne $expected -or
        $result.ApplicationVersion -cne "$expected.$revision" -or $result.ApplicationRevision -cne '0' -or
        $result.IsRevisionIncremented -ine 'False' -or $result.SignManifests -ine 'True') {
        throw "Unexpected ClickOnce properties for ${expected}: $($result | ConvertTo-Json -Compress)"
    }
}

$originalVersion = $env:Version
try {
    $env:Version = $null
    $profile = Join-Path (Split-Path $project) 'Properties/PublishProfiles/ClickOnceProfile.pubxml'
    $profileVersion = ([xml](Get-Content -LiteralPath $profile -Raw)).Project.PropertyGroup.ApplicationVersion
    Assert-ClickOnceProperties (Get-ClickOnceProperties) $profileVersion.Substring(0, $profileVersion.Length - 2)
    foreach ($stable in @('3.0.0', '3.0.1', '3.0.2', '3.1.0', '4.0.0', '65534.65534.65534')) {
        Assert-ClickOnceProperties (Get-ClickOnceProperties "-p:ApplicationVersion=$stable.0") $stable
        Assert-ClickOnceProperties (Get-ClickOnceProperties "-p:ApplicationVersion=$stable.*" '-p:ApplicationRevision=0') $stable '*'
    }
    Assert-ClickOnceProperties (Get-ClickOnceProperties '-p:ApplicationVersion=3.0.2.0' '-p:Version=3.0.2') '3.0.2'

    $invalid = @(
        foreach ($bad in @('', '3.0.0-beta.1', '3.0.0+build', '03.0.0.0', '3.0.1', '3.0.1.1', '100000.0.0.0')) {
            @{ Properties = @("-p:ApplicationVersion=$bad"); Error = 'MAJOR.MINOR.PATCH.0' }
        }
        @{ Properties = @('-p:ApplicationVersion=3.65535.0.0'); Error = 'between 0 and 65534' }
        @{ Properties = @('-p:ApplicationVersion=3.0.2.*', '-p:ApplicationRevision=1'); Error = 'MAJOR.MINOR.PATCH.0' }
        @{ Properties = @('-p:IsRevisionIncremented=true'); Error = 'turn off automatic revision increment' }
        foreach ($override in @('Version=3.0.2', 'Version=0.0.0-dev', 'Version=3.0.1-rc.1', 'InformationalVersion=3.0.2', 'IncludeSourceRevisionInInformationalVersion=true')) {
            @{ Properties = @('-p:ApplicationVersion=3.0.1.0', "-p:$override"); Error = 'application version conflicts' }
        }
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
$buildAttributes = & dotnet msbuild $project -nologo -p:PublishProfile=ClickOnceProfile -t:GetAssemblyAttributes -getItem:AssemblyAttribute
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the ClickOnce assembly attributes.' }
$marker = ($buildAttributes | Out-String | ConvertFrom-Json).Items.AssemblyAttribute | Where-Object {
    $_.Identity -eq 'System.Reflection.AssemblyMetadata' -and $_._Parameter1 -ceq 'Distribution' -and $_._Parameter2 -ceq 'ClickOnce'
}
if (!$marker) { throw 'The ClickOnce profile must embed the ClickOnce distribution marker.' }
Write-Host 'Verified stable ClickOnce version mapping, signing defaults and invalid or conflicting inputs.'

function Assert-ClickOnceArtifacts([string]$PublishDirectory, [string]$Version) {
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
    if ([System.Reflection.AssemblyName]::GetAssemblyName($assembly).Version.ToString() -cne "$Version.0" -or
        [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion -cne $Version) {
        throw 'ClickOnce assembly informational version must be the exact three-component release version.'
    }
    $deps = Get-Content -LiteralPath (Join-Path $applicationDirectory 'sip-testing-tool.deps.json.deploy') -Raw
    if ($deps -match '"(?:StageKit\.|Octokit/)' -or $files -match '^(StageKit\.|Octokit\.)' -or
        (Get-ChildItem -LiteralPath $applicationDirectory -File).Name -match '^(StageKit\.|Octokit\.)') {
        throw 'ClickOnce must exclude the portable updater from the deployment.'
    }
    Assert-AssemblyMetadata $assembly 'ClickOnce' $Version
    Write-Host "Verified the generated $Version.0 ClickOnce manifests, launch-time updates and framework-dependent Avalonia payload."
}

function Assert-AssemblyMetadata([string]$Assembly, [string]$Distribution, [string]$InformationalVersion) {
    $attributes = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($Assembly)).GetCustomAttributesData()
    $marker = $attributes | Where-Object {
        $_.AttributeType -eq [Reflection.AssemblyMetadataAttribute] -and $_.ConstructorArguments[0].Value -ceq 'Distribution'
    } | ForEach-Object { $_.ConstructorArguments[1].Value }
    if (($marker -join ',') -cne $Distribution) {
        throw "Unexpected distribution marker in $Assembly."
    }
    if ($InformationalVersion) {
        $version = $attributes | Where-Object AttributeType -eq ([Reflection.AssemblyInformationalVersionAttribute]) |
            ForEach-Object { $_.ConstructorArguments[0].Value }
        if ($version -cne $InformationalVersion) { throw "Unexpected informational version in $Assembly." }
    }
}

if ($PublishDirectory) {
    if (!$Version) { throw 'Supply -Version when verifying a ClickOnce publish directory.' }
    Assert-ClickOnceArtifacts (Resolve-Path -LiteralPath $PublishDirectory).Path $Version
}

if (!$VerifyPublishing) { return }
if (!$IsWindows) { throw 'ClickOnce publishing verification requires Windows and Visual Studio MSBuild with ClickOnce tooling.' }
$scratch = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "sip-clickonce-$([guid]::NewGuid())")).FullName
$profileCopy = Join-Path $scratch 'ClickOnceProfile.pubxml'
$publish = Join-Path $scratch 'publish'
$project = (Resolve-Path $project).Path
$common = @('-nologo', '-v:minimal', '-p:Configuration=Release')
# The standalone test has no solution build manager to map project-reference configurations.
$ide = @('-p:BuildingInsideVisualStudio=true', '-p:ShouldUnsetParentConfigurationAndPlatform=false',
         "-p:WebPublishProfileFile=$profileCopy",
         "-p:ProjectToOverrideProjectExtensionsPath=$project", "-p:ProjectExtensionsPathForSpecifiedProject=$scratch/obj/",
         '-p:SignManifests=false', '-p:BootstrapperEnabled=false', "-p:PublishDir=$publish/")

function Invoke-PublishBuild {
    & $MSBuildPath $project @common @args
    if ($LASTEXITCODE -ne 0) { throw "MSBuild failed. Artifacts are under $scratch." }
}

function Assert-PortableBuild([string]$Expected) {
    $target = Invoke-PublishBuild '-getProperty:TargetPath' @args
    Assert-DesktopApplicationVersion -ApplicationPath $target -Version $Expected
    Assert-AssemblyMetadata $target $null
}

$env:Version = $null
try {
    Invoke-PublishBuild '-restore' '-t:Build'
    Assert-PortableBuild '0.0.0-dev'

    $profileXml = [xml](Get-Content -LiteralPath $profile -Raw)
    $profileXml.Project.PropertyGroup.ApplicationVersion = '3.0.1.0'
    $profileXml.Save($profileCopy)
    Invoke-PublishBuild '-restore' '-t:Publish' @ide
    Assert-ClickOnceArtifacts $publish '3.0.1'
    Copy-Item -LiteralPath $publish -Destination "$scratch/first" -Recurse

    $profileXml.Project.PropertyGroup.ApplicationVersion = '3.0.2.*'
    $profileXml.Save($profileCopy)
    Invoke-PublishBuild '-t:Build' @ide
    Invoke-PublishBuild '-t:Publish' @ide '-p:NoBuild=true'
    Assert-ClickOnceArtifacts $publish '3.0.2'
    Assert-ClickOnceArtifacts "$scratch/first" '3.0.1'

    $conflict = & $MSBuildPath $project @common @ide '-t:Publish' '-p:AssemblyVersion=3.0.1.0' 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or $conflict -notmatch 'compiled application version does not match') {
        throw "Expected publish to reject a mismatch between the assembly and deployment version. $conflict"
    }

    Invoke-PublishBuild '-restore' '-t:Publish' '-p:PublishProfile=ClickOnceProfile' '-p:NoBuild=true' `
        '-p:SignManifests=false' '-p:BootstrapperEnabled=false' "-p:PublishDir=$scratch/cli/"
    Assert-ClickOnceArtifacts "$scratch/cli" $profileVersion.Substring(0, $profileVersion.Length - 2)

    $portable = @('-p:PublishProfile=Windows-SingleFile', '-p:Version=3.0.3-rc.1')
    Invoke-PublishBuild '-restore' '-t:Publish' @portable "-p:PublishDir=$scratch/portable/"
    Assert-PortableBuild '3.0.3-rc.1' @portable
    Invoke-PublishBuild '-restore' '-t:Build'
    Assert-PortableBuild '0.0.0-dev'
    Write-Host "Verified consecutive ClickOnce releases and switching distributions without cleaning. Artifacts are under $scratch."
} finally {
    $env:Version = $originalVersion
}
