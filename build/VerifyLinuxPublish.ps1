param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][ValidateSet('linux-x64', 'linux-arm64')][string]$RuntimeIdentifier,
    [switch]$RejectSymbolicLinks
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseArchitecture.ps1')

# Stable runtime components distinguish self-contained output without pinning a patch
# version or enumerating every framework assembly and native dependency.
$nativeFiles = @('sip-testing-tool', 'libcoreclr.so', 'libclrjit.so', 'libhostfxr.so', 'libhostpolicy.so', 'libSkiaSharp.so', 'libHarfBuzzSharp.so') +
    @(Get-ChildItem -LiteralPath $Directory -File -Filter '*.so' -Name)
$nativeFiles = @($nativeFiles | Select-Object -Unique)
foreach ($name in $nativeFiles + @('sip-testing-tool.dll', 'sip-testing-tool.deps.json',
    'sip-testing-tool.runtimeconfig.json', 'System.Private.CoreLib.dll')) {
    $file = Get-Item -LiteralPath (Join-Path $Directory $name) -ErrorAction SilentlyContinue
    if ($null -eq $file -or $file.PSIsContainer -or $file.Length -eq 0) {
        throw "Missing self-contained Linux publish file: $name"
    }
    if ($RejectSymbolicLinks -and ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected symbolic link in AppImage payload: $name"
    }
    if ($name -cin $nativeFiles) {
        $stream = [IO.File]::OpenRead($file.FullName)
        try {
            $header = [byte[]]::new(20)
            $stream.ReadExactly($header)
            Assert-LinuxElfArchitecture -Header $header -RuntimeIdentifier $RuntimeIdentifier -Name $name
        } finally { $stream.Dispose() }
    }
}
$deps = Get-Content -LiteralPath (Join-Path $Directory 'sip-testing-tool.deps.json') -Raw | ConvertFrom-Json
if ($deps.runtimeTarget.name -cne ".NETCoreApp,Version=v10.0/$RuntimeIdentifier") {
    throw "The Linux dependency manifest must target .NET 10 for $RuntimeIdentifier."
}
$config = Get-Content -LiteralPath (Join-Path $Directory 'sip-testing-tool.runtimeconfig.json') -Raw | ConvertFrom-Json
$framework = @($config.runtimeOptions.includedFrameworks | Where-Object { $_.name -ceq 'Microsoft.NETCore.App' })
if ($config.runtimeOptions.tfm -cne 'net10.0' -or $config.runtimeOptions.framework -or $config.runtimeOptions.frameworks -or
    $framework.Count -ne 1 -or $framework[0].version -cnotmatch '^10\.0\.\d+$') {
    throw 'The Linux application must include its .NET 10 runtime in a self-contained runtime configuration.'
}
