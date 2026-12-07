function Assert-WindowsAppHostArchitecture {
    param([string]$Path, [string]$RuntimeIdentifier)
    Add-Type -AssemblyName System.Reflection.Metadata
    $machine = switch -CaseSensitive ($RuntimeIdentifier) {
        'win-x64' { 'Amd64' }
        'win-arm64' { 'Arm64' }
        default { throw "Unsupported Windows runtime identifier: $RuntimeIdentifier" }
    }
    $stream = [IO.File]::OpenRead($Path)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($null -eq $pe.PEHeaders.PEHeader -or $pe.PEHeaders.CoffHeader.Machine.ToString() -cne $machine) {
                throw "Expected a native $RuntimeIdentifier PE executable: $Path"
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}

function Assert-LinuxElfArchitecture {
    param([byte[]]$Header, [string]$RuntimeIdentifier, [string]$Name)
    $machine = switch -CaseSensitive ($RuntimeIdentifier) {
        'linux-x64' { 62 }
        'linux-arm64' { 183 }
        default { throw "Unsupported Linux runtime identifier: $RuntimeIdentifier" }
    }
    if ($Header[0] -ne 0x7f -or [Text.Encoding]::ASCII.GetString($Header, 1, 3) -cne 'ELF' -or
        $Header[4] -ne 2 -or $Header[5] -ne 1 -or [BitConverter]::ToUInt16($Header, 18) -ne $machine) {
        throw "Expected native $RuntimeIdentifier ELF architecture: $Name"
    }
}

function Assert-MacAppHostArchitecture {
    param([byte[]]$Header, [string]$RuntimeIdentifier, [string]$Name)
    $cpu = switch -CaseSensitive ($RuntimeIdentifier) {
        'osx-x64' { 0x01000007 }
        'osx-arm64' { 0x0100000c }
        default { throw "Unsupported macOS runtime identifier: $RuntimeIdentifier" }
    }
    if ([BitConverter]::ToUInt32($Header, 0) -ne 0xfeedfacfL -or [BitConverter]::ToUInt32($Header, 4) -ne $cpu) {
        throw "Expected native $RuntimeIdentifier Mach-O architecture: $Name"
    }
}
