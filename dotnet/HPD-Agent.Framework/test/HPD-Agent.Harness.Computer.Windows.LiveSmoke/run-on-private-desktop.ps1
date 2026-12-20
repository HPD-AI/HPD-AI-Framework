# Runs the Windows live smoke on a fresh desktop that is never shown (CreateDesktop in the same window station),
# the way a Host Process desktop unit would: the smoke and the fixture it starts both live there (a child inherits
# its parent's desktop). Prints the smoke's output and exits with its exit code.
#   run-on-private-desktop.ps1 -Smoke <smoke.exe> -Fixture <hpd-uia-fixture.exe>
param([Parameter(Mandatory)] [string] $Smoke, [Parameter(Mandatory)] [string] $Fixture)
$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PrivateDesktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr attributes);
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcessW(string app, string commandLine, IntPtr pa, IntPtr ta, bool inherit, uint flags,
        IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    public static int Run(string desktop, string commandLine)
    {
        IntPtr d = CreateDesktopW(desktop, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000 /* GENERIC_ALL */, IntPtr.Zero);
        if (d == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateDesktop");
        try
        {
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = desktop };
            if (!CreateProcessW(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0x08000000 /* CREATE_NO_WINDOW */,
                    IntPtr.Zero, null, ref si, out var pi))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess");
            WaitForSingleObject(pi.hProcess, 600000);
            GetExitCodeProcess(pi.hProcess, out uint code);
            return (int)code;
        }
        finally { CloseDesktop(d); }
    }
}
'@

$log = Join-Path ([IO.Path]::GetTempPath()) "hpd-private-desktop-smoke.log"
$desktop = "HPD-Spike-" + [Guid]::NewGuid().ToString("N").Substring(0, 8)
# cmd carries the redirection; the smoke and the fixture inherit the desktop from it.
$code = [PrivateDesktop]::Run($desktop, "cmd.exe /c `"`"$Smoke`" --fixture `"$Fixture`" > `"$log`" 2>&1`"")
Get-Content $log
Write-Host "private desktop '$desktop': smoke exited with $code"
exit $code
