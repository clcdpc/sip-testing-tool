#Requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidateSet('sip-console', 'sip-mock-server')][string]$Product,
    [Parameter(Mandatory)][string]$RuntimeIdentifier,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'CommandLineRelease.ps1')
$null = Get-DesktopReleaseVersion -Version $Version -Build
$name = Get-ReleaseAssetName -Product $Product -RuntimeIdentifier $RuntimeIdentifier -Tag "v$Version"
$files = @(Get-CommandLineReleaseFiles $Product $RuntimeIdentifier)
$executable = $files[0]
$repository = Split-Path -Parent $PSScriptRoot
$publishPath = (Resolve-Path -LiteralPath $PublishDirectory).Path
$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ($outputPath.TrimEnd([IO.Path]::DirectorySeparatorChar) -eq $publishPath.TrimEnd([IO.Path]::DirectorySeparatorChar)) {
    throw 'Keep the package destination separate from the publish directory.'
}

$publishNames = @($files | Where-Object { $_ -ceq $executable -or $_ -clike '*LICENSE.*' -or $_ -ceq 'dotnet-THIRD-PARTY-NOTICES.txt' })
$published = @(Get-ChildItem -LiteralPath $publishPath -Force)
if ($published.Count -ne $publishNames.Count -or @($published | Where-Object {
    $_.Name -cnotin $publishNames -or $_.PSIsContainer -or $_.Length -eq 0 -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
}).Count) {
    throw "Expected only the single-file executable and dependency notices in $publishPath. Found: $($published.Name -join ', ')"
}

# Packaging copies the published executable byte for byte, including any Windows signature.
$null = [IO.Directory]::CreateDirectory($outputPath)
$asset = Join-Path $outputPath $name
$temporaryAsset = Join-Path $outputPath ('.package-' + [Guid]::NewGuid().ToString('N'))
try {
    $stream = [IO.File]::Open($temporaryAsset, [IO.FileMode]::CreateNew)
    try {
        $zip = $RuntimeIdentifier.StartsWith('win-')
        $compressed = if ($zip) { $stream } else { [IO.Compression.GZipStream]::new($stream, [IO.Compression.CompressionLevel]::Optimal, $true) }
        try {
            $archive = if ($zip) { [IO.Compression.ZipArchive]::new($compressed, [IO.Compression.ZipArchiveMode]::Create, $true) }
                else { [System.Formats.Tar.TarWriter]::new($compressed, [System.Formats.Tar.TarEntryFormat]::Ustar, $true) }
            try {
                foreach ($file in $files) {
                    $source = if ($file -cin $publishNames) { Join-Path $publishPath $file }
                        elseif ($file -ceq 'LICENSE') { Join-Path $repository $file }
                        else { Join-Path $repository "src/$Product/$file" }
                    if ((Get-Item -LiteralPath $source).Length -le 0) { throw "Empty package input: $source" }
                    if ($zip) {
                        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $source, $file)
                    } else {
                        $entry = [System.Formats.Tar.UstarTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, $file)
                        $entry.Mode = if ($file -ceq $executable) { [IO.UnixFileMode]493 } else { [IO.UnixFileMode]420 } # 0755 or 0644
                        $entry.DataStream = [IO.File]::OpenRead($source)
                        try { $archive.WriteEntry($entry) } finally { $entry.DataStream.Dispose() }
                    }
                }
            } finally { $archive.Dispose() }
        } finally { if (!$zip) { $compressed.Dispose() } }
    } finally { $stream.Dispose() }
    [IO.File]::Move($temporaryAsset, $asset, $true)
} finally { [IO.File]::Delete($temporaryAsset) }
Write-Host "Created $asset ($((Get-Item -LiteralPath $asset).Length) bytes)"
