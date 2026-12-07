# Reads package contents and metadata. TestAppImage.sh handles executable startup.
[CmdletBinding(DefaultParameterSetName = 'Package')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Package')][string]$Directory,
    [Parameter(Mandatory, ParameterSetName = 'File')][string]$PackagePath,
    [Parameter(Mandatory, ParameterSetName = 'Package')]
    [Parameter(Mandatory, ParameterSetName = 'File')][string]$RuntimeIdentifier,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory, ParameterSetName = 'Application')][string]$ApplicationPath
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
. (Join-Path $PSScriptRoot 'ReleaseArchitecture.ps1')
$null = Get-DesktopReleaseVersion -Version $Version
if ($PSCmdlet.ParameterSetName -eq 'Application') {
    Assert-DesktopApplicationVersion -ApplicationPath $ApplicationPath -Version $Version
    return
}
if ($RuntimeIdentifier -cnotin $DesktopReleaseExtensions.Keys) { throw "Unsupported desktop runtime identifier: $RuntimeIdentifier" }

$name = Get-ReleaseAssetName -Product sip-testing-tool -RuntimeIdentifier $RuntimeIdentifier -Tag "v$Version"
$files = if ($PSCmdlet.ParameterSetName -eq 'File') { Get-Item -LiteralPath $PackagePath -Force }
    else { Get-ChildItem -LiteralPath $Directory -Force }
$files = @($files)
if ($files.Count -ne 1 -or $files[0].Name -cne $name -or $files[0].PSIsContainer -or
    ($files[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Expected only $name."
}
$asset = $files[0].FullName
if ((Get-Item -LiteralPath $asset).Length -eq 0) { throw 'The release download is empty.' }
if ($RuntimeIdentifier -like 'win-*') {
    $zip = [IO.Compression.ZipFile]::OpenRead($asset)
    try {
        if ($zip.Entries.Count -ne 1 -or $zip.Entries[0].FullName -cne 'sip-testing-tool.exe' -or $zip.Entries[0].Length -eq 0) {
            throw 'The Windows ZIP must contain exactly one application EXE at its root.'
        }
        $scratch = [IO.Directory]::CreateTempSubdirectory('sip-assembly-verify-')
        $path = Join-Path $scratch.FullName 'sip-testing-tool.exe'
        try {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.Entries[0], $path)
            Assert-WindowsAppHostArchitecture -Path $path -RuntimeIdentifier $RuntimeIdentifier
            # Windows reads the native apphost's version resource before upload.
            if ($IsWindows) { Assert-DesktopApplicationVersion -ApplicationPath $path -Version $Version }
        } finally {
            [IO.File]::Delete($path)
            $scratch.Delete()
        }
    } finally { $zip.Dispose() }
} else {
    $stream = [IO.File]::OpenRead($asset)
    try {
        $header = [byte[]]::new(64)
        $stream.ReadExactly($header)
        Assert-LinuxElfArchitecture -Header $header -RuntimeIdentifier $RuntimeIdentifier -Name 'AppImage runtime'
        if ($header[8] -ne 0x41 -or $header[9] -ne 0x49 -or $header[10] -ne 2) {
            throw 'The Linux download is not a type 2 AppImage.'
        }
        # The pinned type 2 runtime starts SquashFS after the ELF section table or last section.
        $table = [BitConverter]::ToUInt64($header, 40)
        $entrySize = [BitConverter]::ToUInt16($header, 58)
        $entryCount = [BitConverter]::ToUInt16($header, 60)
        $tableSize = $entrySize * [long]$entryCount
        if ($entrySize -ne 64 -or $entryCount -eq 0 -or $table -lt 64 -or $table -gt ($stream.Length - $tableSize)) {
            throw 'Invalid AppImage ELF section table.'
        }
        $tableEnd = [long]$table + $tableSize
        $stream.Position = $tableEnd - $entrySize
        $stream.ReadExactly($header)
        $section = [BitConverter]::ToUInt64($header, 24)
        $sectionSize = [BitConverter]::ToUInt64($header, 32)
        if ($section -gt $stream.Length -or $sectionSize -gt ($stream.Length - [long]$section)) {
            throw 'Invalid AppImage ELF section.'
        }
        $offset = [Math]::Max($tableEnd, ([long]$section + [long]$sectionSize))
        $stream.Position = $offset
        $stream.ReadExactly($header, 0, 4)
        if ([Text.Encoding]::ASCII.GetString($header, 0, 4) -cne 'hsqs') {
            throw 'Missing AppImage SquashFS payload.'
        }
    } finally { $stream.Dispose() }
    if ($IsLinux) {
        $scratch = [IO.Directory]::CreateTempSubdirectory('sip-appimage-verify-')
        try {
            $appDir = Join-Path $scratch.FullName 'squashfs-root'
            & unsquashfs -no-progress -no-xattrs -strict-errors -offset $offset -d $appDir $asset AppRun sip-testing-tool.png sip-testing-tool.desktop usr/bin > $null
            if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the AppImage SquashFS payload.' }
            foreach ($path in @('usr', 'usr/bin', 'AppRun', 'sip-testing-tool.png', 'sip-testing-tool.desktop')) {
                $entry = Get-Item -LiteralPath (Join-Path $appDir $path)
                if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "Unexpected symbolic link in AppImage payload: $path"
                }
                if ($path -cin 'AppRun', 'sip-testing-tool.desktop') {
                    & test -f $entry.FullName
                    if ($LASTEXITCODE -ne 0) { throw "Expected a regular AppImage file: $path" }
                }
            }
            & (Join-Path $PSScriptRoot 'VerifyLinuxPublish.ps1') -Directory (Join-Path $appDir 'usr/bin') -RuntimeIdentifier $RuntimeIdentifier -RejectSymbolicLinks
            foreach ($executable in @('AppRun', 'usr/bin/sip-testing-tool')) {
                $mode = [IO.File]::GetUnixFileMode((Join-Path $appDir $executable))
                if (($mode -band [IO.UnixFileMode]::UserExecute) -eq 0) {
                    throw "The AppImage executable permission is missing: $executable"
                }
            }
            $launcher = Get-Content -LiteralPath (Join-Path $appDir 'AppRun') -Raw
            $expectedLauncher = @('#!/bin/sh', 'app_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)',
                'exec "$app_dir/usr/bin/sip-testing-tool" "$@"') -join "`n"
            if ($launcher.TrimEnd("`n") -cne $expectedLauncher) {
                throw 'AppRun must launch the bundled native application directly.'
            }
            $icon = Get-Item -LiteralPath (Join-Path $appDir 'sip-testing-tool.png')
            if ($icon.Length -eq 0) { throw 'The AppImage icon is empty.' }
            $desktop = Get-Content -LiteralPath (Join-Path $appDir 'sip-testing-tool.desktop')
            foreach ($entry in @('Type=Application', 'Name=SIP Testing Tool', 'Exec=sip-testing-tool',
                'Icon=sip-testing-tool', 'Categories=Utility;Development;', 'Terminal=false')) {
                if (@($desktop | Where-Object { $_ -ceq $entry }).Count -ne 1) {
                    throw "Missing AppImage desktop metadata: $entry"
                }
            }
            Assert-DesktopApplicationVersion -ApplicationPath (Join-Path $appDir 'usr/bin/sip-testing-tool.dll') -Version $Version
            $metadata = @($desktop | Where-Object { $_.StartsWith('X-AppImage-Version=', [StringComparison]::Ordinal) })
            if ($metadata.Count -ne 1 -or $metadata[0] -cne "X-AppImage-Version=$Version") {
                throw 'The AppImage version metadata does not match the release version.'
            }
        } finally {
            $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
            if (-not $scratch.FullName.StartsWith($temporaryRoot, [StringComparison]::Ordinal) -or
                -not $scratch.Name.StartsWith('sip-appimage-verify-', [StringComparison]::Ordinal)) {
                throw 'The verification scratch directory is outside the expected temporary location.'
            }
            $scratch.Delete($true)
        }
    }
}
Write-Host "Verified $name"
