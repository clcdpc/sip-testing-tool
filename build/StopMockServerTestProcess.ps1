#Requires -Version 7.4
param([Parameter(Mandatory)][uint32]$TargetProcessId)
$ErrorActionPreference = 'Stop'

# Run in a helper so attaching to the mock server does not detach the test runner.
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class MockServerTestConsole
{
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint GetConsoleProcessList([Out] uint[] processes, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);

    public static void Stop(uint target)
    {
        FreeConsole();
        if (!AttachConsole(target))
        {
            throw new Win32Exception();
        }
        try
        {
            var processes = new uint[2];
            if (GetConsoleProcessList(processes, 2) != 2 || Array.IndexOf(processes, target) < 0)
            {
                throw new InvalidOperationException("Expected the mock server's isolated test console.");
            }
            if (!SetConsoleCtrlHandler(IntPtr.Zero, true) || !GenerateConsoleCtrlEvent(0, 0))
            {
                throw new Win32Exception();
            }
        }
        finally { FreeConsole(); }
    }
}
'@
[MockServerTestConsole]::Stop($TargetProcessId)
