#Requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidateSet('sip-console', 'sip-mock-server')][string]$Product,
    [Parameter(Mandatory)][string]$RuntimeIdentifier,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$PackagePath,
    [string]$ExtractDirectory
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CommandLineRelease.ps1')
. (Join-Path $PSScriptRoot 'ReleaseArchitecture.ps1')
$null = Get-DesktopReleaseVersion -Version $Version -Build
$name = Get-ReleaseAssetName -Product $Product -RuntimeIdentifier $RuntimeIdentifier -Tag "v$Version"
$asset = Get-Item -LiteralPath $PackagePath -Force
if ($asset.Name -cne $name -or $asset.PSIsContainer -or $asset.Length -eq 0 -or ($asset.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Expected a nonempty package named $name."
}
$expected = @(Get-CommandLineReleaseFiles $Product $RuntimeIdentifier)
$executable = $expected[0]
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

function Get-ExtractionPath([string]$Name, [long]$Length) {
    if ($Name -cnotin $expected -or $Length -le 0 -or !$seen.Add($Name)) {
        throw "Unexpected, empty, or duplicate archive entry: $Name"
    }
    $path = Join-Path $ExtractDirectory $Name
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $path))
    $path
}

$scratch = $null
try {
    if (!$ExtractDirectory) {
        $scratch = [IO.Directory]::CreateTempSubdirectory('sip-cli-verify-')
        $ExtractDirectory = $scratch.FullName
    } else {
        $ExtractDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ExtractDirectory)
        $destination = [IO.Directory]::CreateDirectory($ExtractDirectory)
        if (($destination.Attributes -band [IO.FileAttributes]::ReparsePoint) -or @(Get-ChildItem -LiteralPath $ExtractDirectory -Force).Count) {
            throw "Use an empty extraction directory: $ExtractDirectory"
        }
    }

    if ($RuntimeIdentifier.StartsWith('win-')) {
        $zip = [IO.Compression.ZipFile]::OpenRead($asset.FullName)
        try {
            foreach ($entry in $zip.Entries) {
                if ((($entry.ExternalAttributes -shr 16) -band 0xf000) -notin 0, 0x8000) {
                    throw "Expected a regular ZIP entry: $($entry.FullName)"
                }
                $path = Get-ExtractionPath $entry.FullName $entry.Length
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path)
                if ((Get-Item -LiteralPath $path).Length -ne $entry.Length) { throw "Incomplete ZIP entry: $($entry.FullName)" }
            }
        } finally { $zip.Dispose() }
    } else {
        $stream = [IO.File]::OpenRead($asset.FullName)
        try {
            $gzip = [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionMode]::Decompress, $true)
            try {
                $tar = [System.Formats.Tar.TarReader]::new($gzip, $true)
                try {
                    while ($null -ne ($entry = $tar.GetNextEntry($false))) {
                        if ($entry.EntryType -ne [System.Formats.Tar.TarEntryType]::RegularFile) { throw "Expected a regular tar entry: $($entry.Name)" }
                        $mode = if ($entry.Name -ceq $executable) { 493 } else { 420 }
                        if ([int]$entry.Mode -ne $mode) { throw "Unexpected Unix permissions on $($entry.Name)." }
                        $path = Get-ExtractionPath $entry.Name $entry.Length
                        $entry.ExtractToFile($path, $false)
                    }
                } finally { $tar.Dispose() }
                $gzip.CopyTo([IO.Stream]::Null)
            } finally { $gzip.Dispose() }
        } finally { $stream.Dispose() }
    }
    if ($seen.Count -ne $expected.Count) { throw "Missing archive entries in ${name}: $($expected.Where({ !$seen.Contains($_) }) -join ', ')" }

    $application = Join-Path $ExtractDirectory $executable
    if ($RuntimeIdentifier.StartsWith('win-')) {
        Assert-WindowsAppHostArchitecture -Path $application -RuntimeIdentifier $RuntimeIdentifier
        if ($IsWindows) {
            Assert-DesktopApplicationVersion -ApplicationPath $application -Version $Version
            $fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($application).FileVersion
            if ($fileVersion -cne (($Version -split '[-+]', 2)[0] + '.0')) { throw "Incorrect Windows file version: $fileVersion" }
        }
    } else {
        if (!$IsWindows -and !([IO.File]::GetUnixFileMode($application) -band [IO.UnixFileMode]::UserExecute)) {
            throw "Executable permissions were lost when extracting $name."
        }
        $stream = [IO.File]::OpenRead($application)
        try {
            $header = [byte[]]::new(64)
            $stream.ReadExactly($header)
        } finally { $stream.Dispose() }
        if ($RuntimeIdentifier.StartsWith('linux-')) {
            Assert-LinuxElfArchitecture -Header $header -RuntimeIdentifier $RuntimeIdentifier -Name $executable
        } else {
            Assert-MacAppHostArchitecture -Header $header -RuntimeIdentifier $RuntimeIdentifier -Name $executable
        }
    }
    Write-Host "Verified $name"
} finally {
    if ($scratch) { Remove-CommandLineScratchDirectory $scratch }
}
