. (Join-Path $PSScriptRoot 'ReleaseVersion.ps1')

function Get-CommandLineReleaseFiles([string]$Product, [string]$RuntimeIdentifier) {
    $extension = if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } else { '' }
    "$Product$extension"
    'README.md'
    'LICENSE'
    'dotnet-LICENSE.txt'
    'dotnet-THIRD-PARTY-NOTICES.txt'
    if ($Product -ceq 'sip-console') {
        'Newtonsoft.Json-LICENSE.md'
        'Examples/acs-status.json'
        'Examples/mock-standard.json'
    } else {
        'examples/standard.sipc'
        'examples/polaris.sipc'
    }
}

function Remove-CommandLineScratchDirectory([IO.DirectoryInfo]$Directory) {
    $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $Directory.FullName.StartsWith($temporaryRoot, [StringComparison]::Ordinal) -or
        -not $Directory.Name.StartsWith('sip-cli-', [StringComparison]::Ordinal)) {
        throw 'The command-line package scratch directory is outside the expected temporary location.'
    }
    $Directory.Delete($true)
}
