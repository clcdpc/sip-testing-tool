# Reads package contents and metadata. TestAppImage.sh handles executable startup.
[CmdletBinding(DefaultParameterSetName = 'Package')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Package')][string]$Directory,
    [Parameter(Mandatory, ParameterSetName = 'Package')][ValidateSet('win-x64', 'linux-x64', 'osx-arm64', 'osx-x64')][string]$RuntimeIdentifier,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory, ParameterSetName = 'Application')][string]$ApplicationPath
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')
$null = Get-DesktopReleaseVersion -Version $Version
if ($PSCmdlet.ParameterSetName -eq 'Application') {
    Assert-DesktopApplicationVersion -ApplicationPath $ApplicationPath -Version $Version
    return
}

function Assert-ArchiveApplication {
    param([IO.Compression.ZipArchiveEntry]$Entry, [switch]$WindowsExecutable)
    $scratch = [IO.Directory]::CreateTempSubdirectory('sip-assembly-verify-')
    $path = Join-Path $scratch.FullName $Entry.Name
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($Entry, $path)
        if ($WindowsExecutable) {
            Add-Type -AssemblyName System.Reflection.Metadata
            $stream = [IO.File]::OpenRead($path)
            try {
                $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
                try {
                    if ($null -eq $pe.PEHeaders.PEHeader -or
                        $pe.PEHeaders.CoffHeader.Machine -ne [System.Reflection.PortableExecutable.Machine]::Amd64) {
                        throw 'The Windows ZIP must contain a Windows x64 PE executable.'
                    }
                } finally { $pe.Dispose() }
            } finally { $stream.Dispose() }
        }
        # Windows reads the native apphost's version resource before upload.
        if (-not $WindowsExecutable -or $IsWindows) {
            Assert-DesktopApplicationVersion -ApplicationPath $path -Version $Version
        }
    } finally {
        [IO.File]::Delete($path)
        $scratch.Delete()
    }
}

$extension = if ($RuntimeIdentifier -eq 'linux-x64') { 'AppImage' } else { 'zip' }
$name = "SIP-Testing-Tool_${RuntimeIdentifier}_v$Version.$extension"
$files = @(Get-ChildItem -LiteralPath $Directory -Force)
if ($files.Count -ne 1 -or $files[0].Name -cne $name -or $files[0].PSIsContainer -or
    ($files[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Expected only $name."
}
$asset = [IO.Path]::GetFullPath((Join-Path $Directory $name))
if ((Get-Item -LiteralPath $asset).Length -eq 0) { throw 'The release download is empty.' }
if ($RuntimeIdentifier -eq 'win-x64') {
    $zip = [IO.Compression.ZipFile]::OpenRead($asset)
    try {
        if ($zip.Entries.Count -ne 1 -or $zip.Entries[0].FullName -cne 'sip-testing-tool.exe' -or $zip.Entries[0].Length -eq 0) {
            throw 'The Windows ZIP must contain exactly one application EXE at its root.'
        }
        Assert-ArchiveApplication -Entry $zip.Entries[0] -WindowsExecutable
    } finally { $zip.Dispose() }
} elseif ($RuntimeIdentifier.StartsWith('osx-', [StringComparison]::Ordinal)) {
    $zip = [IO.Compression.ZipFile]::OpenRead($asset)
    try {
        $root = 'SIP Testing Tool.app/Contents/'
        foreach ($path in @('Info.plist', 'MacOS/sip-testing-tool', 'MacOS/sip-update-files', 'Resources/app.icns',
            'Resources/sip-testing-tool.dll', 'Resources/System.Private.CoreLib.dll',
            'Resources/sip-testing-tool.runtimeconfig.json', 'Frameworks/libcoreclr.dylib',
            'Frameworks/libhostfxr.dylib', 'Frameworks/libhostpolicy.dylib', '_CodeSignature/CodeResources')) {
            $entry = $zip.GetEntry($root + $path)
            if ($null -eq $entry -or $entry.Length -eq 0) { throw "Missing macOS bundle file: $path" }
        }
        foreach ($entry in $zip.Entries) {
            if (($entry.FullName -cnotlike 'SIP Testing Tool.app/*' -and $entry.FullName -cnotlike '__MACOSX/*') -or
                $entry.FullName -cmatch '(^|/)\.\.(/|$)') {
                throw "Unexpected macOS ZIP entry: $($entry.FullName)"
            }
        }
        Assert-ArchiveApplication -Entry $zip.GetEntry($root + 'Resources/sip-testing-tool.dll')
        $expectedCpu = if ($RuntimeIdentifier -eq 'osx-arm64') { 0x0100000c } else { 0x01000007 }
        foreach ($executable in @('sip-testing-tool', 'sip-update-files')) {
            $stream = $zip.GetEntry($root + 'MacOS/' + $executable).Open()
            try {
                $header = [byte[]]::new(8)
                $stream.ReadExactly($header)
                if ([BitConverter]::ToUInt32($header, 0) -ne 0xfeedfacfL -or [BitConverter]::ToUInt32($header, 4) -ne $expectedCpu) {
                    throw "The macOS executable $executable does not match $RuntimeIdentifier."
                }
            } finally { $stream.Dispose() }
        }
        $reader = [IO.StreamReader]::new($zip.GetEntry($root + 'Info.plist').Open())
        try { [xml]$plist = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $bundleVersion = ($Version -split '[-+]', 2)[0]
        foreach ($key in @('CFBundleVersion', 'CFBundleShortVersionString')) {
            $value = $plist.SelectSingleNode("/plist/dict/key[.='$key']/following-sibling::*[1]")
            if ($null -eq $value -or $value.InnerText -cne $bundleVersion) { throw "Incorrect macOS $key." }
        }
        $reader = [IO.StreamReader]::new($zip.GetEntry($root + 'Resources/sip-testing-tool.runtimeconfig.json').Open())
        try { $config = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
        if (-not $config.runtimeOptions.includedFrameworks -or $config.runtimeOptions.framework -or $config.runtimeOptions.frameworks) {
            throw 'The macOS download must include its .NET runtime.'
        }
    } finally { $zip.Dispose() }
    if ($IsMacOS) {
        $scratch = [IO.Directory]::CreateTempSubdirectory('sip-macos-verify-')
        try {
            & ditto -x -k $asset $scratch.FullName
            if ($LASTEXITCODE -ne 0) { throw 'Could not extract the macOS release.' }
            & codesign --verify --deep --strict (Join-Path $scratch.FullName 'SIP Testing Tool.app')
            if ($LASTEXITCODE -ne 0) { throw 'The extracted macOS signature is invalid.' }
        } finally {
            $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
            if (-not $scratch.FullName.StartsWith($temporaryRoot, [StringComparison]::Ordinal) -or
                -not $scratch.Name.StartsWith('sip-macos-verify-', [StringComparison]::Ordinal)) {
                throw 'The verification scratch directory is outside the expected temporary location.'
            }
            $scratch.Delete($true)
        }
    }
} else {
    $stream = [IO.File]::OpenRead($asset)
    try {
        $header = [byte[]]::new(64)
        $stream.ReadExactly($header)
        if ($header[0] -ne 0x7f -or [Text.Encoding]::ASCII.GetString($header, 1, 3) -cne 'ELF' -or
            $header[4] -ne 2 -or $header[5] -ne 1 -or [BitConverter]::ToUInt16($header, 18) -ne 62 -or
            $header[8] -ne 0x41 -or $header[9] -ne 0x49 -or $header[10] -ne 2) {
            throw 'The Linux download is not a type 2 x64 AppImage.'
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
            & (Join-Path $PSScriptRoot 'VerifyLinuxPublish.ps1') -Directory (Join-Path $appDir 'usr/bin') -RejectSymbolicLinks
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
