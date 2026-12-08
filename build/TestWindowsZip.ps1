param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows ZIP startup requires Windows.' }
$packages = @(Get-ChildItem -LiteralPath $Directory -Filter 'SIP-Testing-Tool_win-*.zip' -File)
if ($packages.Count -ne 1) { throw 'Expected exactly one Windows desktop ZIP for startup testing.' }
$scratch = [IO.Directory]::CreateTempSubdirectory('sip-windows-startup-')
$application = Join-Path $scratch.FullName 'sip-testing-tool.exe'
$process = $null
try {
    $zip = [IO.Compression.ZipFile]::OpenRead($packages[0].FullName)
    try { [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('sip-testing-tool.exe'), $application) }
    finally { $zip.Dispose() }
    $process = [Diagnostics.Process]::Start([Diagnostics.ProcessStartInfo]::new($application))
    $title = 'SIP Testing Tool v' + ($Version -split '\+', 2)[0]
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 250
        $process.Refresh()
    } until ($process.HasExited -or $process.MainWindowTitle -ceq $title -or [DateTime]::UtcNow -gt $deadline)
    if ($process.HasExited -or $process.MainWindowTitle -cne $title) {
        throw "The packaged application did not open its '$title' window."
    }
    Write-Host "Verified Windows ZIP startup and window title '$title'."
} finally {
    if ($process) {
        if (!$process.HasExited -and (!$process.CloseMainWindow() -or !$process.WaitForExit(5000))) {
            $process.Kill()
            $process.WaitForExit()
        }
        $process.Dispose()
    }
    [IO.File]::Delete($application)
    $scratch.Delete()
}
