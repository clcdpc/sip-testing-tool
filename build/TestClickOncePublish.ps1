param(
    [string]$PublishDirectory,
    [string]$Version,
    [string]$MSBuildPath = 'msbuild',
    [switch]$VerifyPublishing
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
$project = Join-Path $PSScriptRoot '../src/sip-testing-tool/sip-testing-tool.csproj'
$versionProperties = 'Version,PackageVersion,AssemblyVersion,FileVersion,InformationalVersion,IncludeSourceRevisionInInformationalVersion'
$properties = "$versionProperties,ApplicationVersion,ApplicationRevision,IsRevisionIncremented,SignManifests"

function Get-ClickOnceProperties {
    $result = & dotnet msbuild $project -nologo -p:PublishProfile=ClickOnceProfile -t:GetAssemblyVersion "-getProperty:$properties" @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($result | Out-String) }
    ($result | Out-String | ConvertFrom-Json).Properties
}

function Assert-ClickOnceProperties($result, [string]$expected, [string]$revision = '0') {
    if ($result.Version -cne $expected -or $result.PackageVersion -cne $expected -or $result.InformationalVersion -cne $expected -or
        $result.AssemblyVersion -cne "$expected.0" -or $result.FileVersion -cne "$expected.0" -or
        $result.IncludeSourceRevisionInInformationalVersion -ine 'false' -or
        $result.ApplicationVersion -cne "$expected.$revision" -or $result.ApplicationRevision -cne '0' -or
        $result.IsRevisionIncremented -ine 'False' -or $result.SignManifests -ine 'True') {
        throw "Unexpected ClickOnce properties for ${expected}: $($result | ConvertTo-Json -Compress)"
    }
}

$profile = Join-Path (Split-Path $project) 'Properties/PublishProfiles/ClickOnceProfile.pubxml'
$profileVersion = ([xml](Get-Content -LiteralPath $profile -Raw)).Project.PropertyGroup.ApplicationVersion
$profileStableVersion = $profileVersion -replace '\.(0|\*)$'
Assert-ClickOnceProperties (Get-ClickOnceProperties) $profileStableVersion ($profileVersion.Split('.')[-1])
foreach ($stable in @('3.0.0', '3.0.1', '3.0.2', '3.1.0', '4.0.0', '65534.65534.65534')) {
    Assert-ClickOnceProperties (Get-ClickOnceProperties "-p:ApplicationVersion=$stable.0") $stable
    Assert-ClickOnceProperties (Get-ClickOnceProperties "-p:ApplicationVersion=$stable.*" '-p:ApplicationRevision=0') $stable '*'
}

$inheritedCases = @(
    '-p:Version=0.0.0-dev'
    '-p:PackageVersion=0.0.0-dev'
    '-p:InformationalVersion=0.0.0-dev'
    '-p:InformationalVersion=0.0.0-dev+0123456789abcdef'
    '-p:IncludeSourceRevisionInInformationalVersion=true'
    '-p:AssemblyVersion=0.0.0.0'
    '-p:FileVersion=0.0.0.0'
)
foreach ($inherited in $inheritedCases) {
    Assert-ClickOnceProperties (Get-ClickOnceProperties '-p:ApplicationVersion=3.0.2.0' $inherited) '3.0.2'
}
$previousRelease = @('-p:_ClickOnceVersion=3.0.1', '-p:Version=3.0.1-rc.1', '-p:PackageVersion=3.0.1-rc.1',
                     '-p:AssemblyVersion=3.0.1.0', '-p:FileVersion=3.0.1.0', '-p:SourceRevisionId=0123456789abcdef',
                     '-p:InformationalVersion=3.0.1-rc.1+0123456789abcdef', '-p:IncludeSourceRevisionInInformationalVersion=true')
Assert-ClickOnceProperties (Get-ClickOnceProperties '-p:ApplicationVersion=3.0.2.0' @previousRelease) '3.0.2'

$invalid = @(
    foreach ($bad in @('', '3.0.0-beta.1', '3.0.0+build', '03.0.0.0', '3.0.1', '3.0.1.1', '100000.0.0.0')) {
        @{ Properties = @("-p:ApplicationVersion=$bad"); Error = @('MAJOR.MINOR.PATCH.0', "ApplicationVersion='$bad'") }
    }
    @{ Properties = @('-p:ApplicationVersion=3.65535.0.0'); Error = @('between 0 and 65534', "ApplicationVersion='3.65535.0.0'") }
    @{ Properties = @('-p:ApplicationVersion=3.0.2.1', '-p:_ClickOnceVersion=3.0.1'); Error = @('MAJOR.MINOR.PATCH.0', "ApplicationVersion='3.0.2.1'") }
    @{ Properties = @('-p:ApplicationVersion=3.0.2.*', '-p:ApplicationRevision=1'); Error = @('MAJOR.MINOR.PATCH.0', "ApplicationRevision='1'") }
    @{ Properties = @('-p:IsRevisionIncremented=true'); Error = @('turn off automatic revision increment', "IsRevisionIncremented='true'") }
)
foreach ($case in $invalid) {
    $failure = ''
    $inputs = $case.Properties
    try { $null = Get-ClickOnceProperties @inputs } catch { $failure = $_.Exception.Message }
    foreach ($expected in $case.Error) {
        if (!$failure.Contains($expected)) { throw "Expected ClickOnce to reject $($case.Properties): $failure" }
    }
}
$buildAttributes = & dotnet msbuild $project -nologo -p:PublishProfile=ClickOnceProfile -t:GetAssemblyAttributes -getItem:AssemblyAttribute
if ($LASTEXITCODE -ne 0) { throw 'Could not generate the ClickOnce assembly attributes.' }
$marker = ($buildAttributes | Out-String | ConvertFrom-Json).Items.AssemblyAttribute | Where-Object {
    $_.Identity -eq 'System.Reflection.AssemblyMetadata' -and $_._Parameter1 -ceq 'Distribution' -and $_._Parameter2 -ceq 'ClickOnce'
}
if (!$marker) { throw 'The ClickOnce profile must embed the ClickOnce distribution marker.' }
Write-Host 'Verified ClickOnce version mapping, inherited globals, signing defaults and invalid publish versions.'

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
    $fileInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly)
    if ([System.Reflection.AssemblyName]::GetAssemblyName($assembly).Version.ToString() -cne "$Version.0" -or
        $fileInfo.FileVersion -cne "$Version.0" -or $fileInfo.ProductVersion -cne $Version) {
        throw "The published assembly must have AssemblyVersion and FileVersion $Version.0 and InformationalVersion $Version."
    }
    $deps = Get-Content -LiteralPath (Join-Path $applicationDirectory 'sip-testing-tool.deps.json.deploy') -Raw
    $applicationLibrary = (ConvertFrom-Json $deps).libraries.PSObject.Properties.Name -clike 'sip-testing-tool/*'
    if (($applicationLibrary -join ', ') -cne "sip-testing-tool/$Version") {
        throw "Expected sip-testing-tool/$Version in the dependency manifest. Found '$($applicationLibrary -join ', ')'."
    }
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
$ide = @('-p:BuildingInsideVisualStudio=true', '-p:BuildProjectReferences=false', '-p:ShouldUnsetParentConfigurationAndPlatform=false',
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

Invoke-PublishBuild '-restore' '-t:Build'
Assert-PortableBuild '0.0.0-dev'
$ordinaryBuild = (Invoke-PublishBuild '-t:GetAssemblyAttributes' "-getProperty:$versionProperties" | Out-String | ConvertFrom-Json).Properties
$inheritedBuild = foreach ($property in $versionProperties.Split(',')) {
    "-p:$property=$($ordinaryBuild.$property)"
}

$profileXml = [xml](Get-Content -LiteralPath $profile -Raw)
$profileXml.Project.PropertyGroup.ApplicationVersion = '3.0.1.0'
$profileXml.Save($profileCopy)
Invoke-PublishBuild '-restore' '-t:PublishOnly' @ide @inheritedBuild '-p:NoBuild=true'
Assert-ClickOnceArtifacts $publish '3.0.1'
$restoredVersion = (Get-Content -LiteralPath "$scratch/obj/project.assets.json" -Raw | ConvertFrom-Json).project.version
if ($restoredVersion -cne '3.0.1') { throw "Expected 3.0.1 in project.assets.json. Found '$restoredVersion'." }
Copy-Item -LiteralPath $publish -Destination "$scratch/first" -Recurse

Invoke-PublishBuild '-t:PublishOnly' @ide @inheritedBuild '-p:NoBuild=true' '-p:ApplicationVersion=3.0.2.*' '-p:_ClickOnceVersion=3.0.1'
Assert-ClickOnceArtifacts $publish '3.0.2'
Assert-ClickOnceArtifacts "$scratch/first" '3.0.1'

$patch = 3
foreach ($inherited in $inheritedCases) {
    $stable = "3.0.$patch"
    $profileXml.Project.PropertyGroup.ApplicationVersion = "$stable.0"
    $profileXml.Save($profileCopy)
    Invoke-PublishBuild '-t:Publish' @ide '-p:NoBuild=true' $inherited
    Assert-ClickOnceArtifacts $publish $stable
    $patch++
}

$conflict = & $MSBuildPath $project @common @ide '-t:Publish' '-p:GenerateAssemblyInformationalVersionAttribute=false' 2>&1 | Out-String
if ($LASTEXITCODE -eq 0 -or $conflict -notmatch 'compiled application version does not match.*InformationalVersion \(product version\)=') {
    throw "Expected publish to report the mismatched compiled informational version. $conflict"
}

Invoke-PublishBuild '-restore' '-t:Publish' '-p:PublishProfile=ClickOnceProfile' '-p:NoBuild=true' `
    '-p:SignManifests=false' '-p:BootstrapperEnabled=false' "-p:PublishDir=$scratch/cli/"
Assert-ClickOnceArtifacts "$scratch/cli" $profileStableVersion

$portable = @('-p:PublishProfile=Windows-SingleFile', '-p:Version=3.0.3-rc.1')
Invoke-PublishBuild '-restore' '-t:Publish' @portable "-p:PublishDir=$scratch/portable/"
Assert-PortableBuild '3.0.3-rc.1' @portable
Invoke-PublishBuild '-restore' '-t:Build'
Assert-PortableBuild '0.0.0-dev'
Write-Host "Verified consecutive ClickOnce releases with simulated IDE MSBuild invocations and switching distributions without cleaning. Artifacts are under $scratch."
