using System.Runtime.Versioning;
using System.Text;
using HPD.Environment.Sandboxing.Platforms.Windows;

namespace HPD.Environment.HostProcess;

/// <summary>
/// The one step on Windows that needs an administrator: it opens to our sandboxes what Windows keeps from every AppContainer and what
/// developer tools cannot do without. Without it the sandbox holds just the same, but git, Node.js and much of Python end at once in it.
/// <list type="number">
/// <item>The null device, to read and to write, and the device that knows the names of the drives, only to ask it. Windows forgets this when it
/// restarts, so a task sets it at each start.</item>
/// <item>The attributes of each drive's top folder and of the folder with the users: that they are there, not what is in them. The folders
/// below them, down to a project, a sandbox opens itself.</item>
/// <item>Folders with tools, if some are named, to read and to run, and that the folders above them are there.</item>
/// </list>
/// All of it is given to a capability that only our sandboxes have (<see cref="Capability"/>), not to other apps.
/// </summary>
public static class WindowsSandboxSetup
{
    /// <summary>The identity that the entries name.</summary>
    public static string Capability => WindowsSandboxCapability.Value;

    private const string TaskName = "Devices for HPD sandboxes";

    // Windows PowerShell changes the entries of a folder only together with everything below it, and those of a device not at all.
    private const string Entries = """
        $entries = @'
        using System;
        using System.ComponentModel;
        using System.IO;
        using System.Runtime.InteropServices;
        using System.Security.AccessControl;
        using System.Security.Principal;
        using Microsoft.Win32.SafeHandles;
        public static class HpdEntries {
          [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
          static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
          [DllImport("advapi32.dll", SetLastError = true)]
          static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor, uint size, out uint needed);
          [DllImport("advapi32.dll", SetLastError = true)]
          static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
          // Whether every app that Windows confines may do this already, as in Program Files, whose entries not even an administrator can change:
          // with the folder itself, or also with all that is in it.
          public static bool IsOpen(string path, int access, bool inside) {
            InheritanceFlags below = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (FileSystemAccessRule rule in new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier)))
              if (rule.IdentityReference.Value == "S-1-15-2-1" && rule.AccessControlType == AccessControlType.Allow &&
                  (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 && ((int)rule.FileSystemRights & access) == access &&
                  (!inside || (rule.InheritanceFlags & below) == below)) return true;
            return false;
          }
          // Replaces what the identity has on this one object. An access of 0 only takes it away.
          public static void Set(string path, string identity, int access) {
            using (SafeFileHandle handle = CreateFileW(path, 0x60000, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)) {
              if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open " + path);
              uint size;
              GetKernelObjectSecurity(handle, 4, null, 0, out size);
              byte[] bytes = new byte[size];
              if (!GetKernelObjectSecurity(handle, 4, bytes, size, out size)) throw new Win32Exception();
              RawSecurityDescriptor security = new RawSecurityDescriptor(bytes, 0);
              RawAcl list = security.DiscretionaryAcl;
              if (list == null) return;
              SecurityIdentifier sid = new SecurityIdentifier(identity);
              for (int i = list.Count - 1; i >= 0; i--) {
                CommonAce entry = list[i] as CommonAce;
                if (entry != null && (entry.AceFlags & AceFlags.Inherited) == 0 && entry.SecurityIdentifier.Equals(sid)) list.RemoveAce(i);
              }
              if (access != 0) {
                int index = 0;
                while (index < list.Count && (list[index].AceFlags & AceFlags.Inherited) == 0) index++;
                list.InsertAce(index, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, access, sid, false, null));
              }
              if ((security.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0)
                security.SetFlags(security.ControlFlags | ControlFlags.DiscretionaryAclAutoInheritRequired);
              bytes = new byte[security.BinaryLength];
              security.GetBinaryForm(bytes, 0);
              if (!SetKernelObjectSecurity(handle, 4, bytes)) throw new Win32Exception();
            }
          }
        }
        '@
        Add-Type -TypeDefinition $entries
        """;

    private const string Common = """
        $ErrorActionPreference = 'Stop'
        $dir = Join-Path $env:ProgramFiles 'HPD'
        $atStart = Join-Path $dir 'sandbox-devices.ps1'
        $read = Join-Path $dir 'sandbox-folders.txt'
        $above = Join-Path $dir 'sandbox-folders-above.txt'
        $seen = @([IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq 'Fixed' -and $_.IsReady -and $_.DriveFormat -in 'NTFS', 'ReFS' } | ForEach-Object { $_.Name })
        $seen += (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList').ProfilesDirectory
        """;

    /// <summary>The script that an administrator runs, in Windows PowerShell. Running it again is safe.</summary>
    /// <param name="tools">Folders with tools that every sandbox may read and run, such as those of npm or pip. All of each is opened, so none should hold secrets.</param>
    public static string Script(IReadOnlyList<string>? tools = null)
    {
        foreach (string tool in tools ?? [])
        {
            if (tool.Length < 4 || tool[1] != ':' || tool[2] != '\\' || tool.AsSpan().IndexOfAny("\r\n\"*?<>|") >= 0)
                throw new ArgumentException($"'{tool}' is not the full path of a folder with tools.", nameof(tools));
        }

        string devices = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"""
            [HpdEntries]::Set('{WindowsAccess.NullDevice}', '{Capability}', {WindowsAccess.ReadAndWrite})
            [HpdEntries]::Set('{WindowsAccess.MountPoints}', '{Capability}', {WindowsAccess.SeeAttributes})
            """);
        var s = new StringBuilder();
        s.AppendLine("# Opens to HPD's sandboxes what developer tools need on Windows. Safe to run again.");
        s.AppendLine(Common);
        s.AppendLine($"$capability = '{Capability}'");
        s.AppendLine(Entries);
        s.AppendLine();
        s.AppendLine("# 1. The null device, and to ask for the names of the drives: now and at each start of Windows, which forgets it.");
        s.AppendLine(devices);
        s.AppendLine("New-Item -ItemType Directory -Force -Path $dir | Out-Null");
        s.AppendLine("$script = \"Add-Type -TypeDefinition @'`n$entries`n'@`n\" + @'");
        s.AppendLine(devices);
        s.AppendLine("'@");
        s.AppendLine("Set-Content -Path $atStart -Value $script -Encoding UTF8");
        s.AppendLine("$action = New-ScheduledTaskAction -Execute \"$env:SystemRoot\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -Argument \"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `\"$atStart`\"\"");
        s.AppendLine("$principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest");
        s.AppendLine("$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries");
        s.AppendLine($"Register-ScheduledTask -TaskPath '\\HPD\\' -TaskName '{TaskName}' -Action $action -Trigger (New-ScheduledTaskTrigger -AtStartup) -Principal $principal -Settings $settings -Force | Out-Null");
        s.AppendLine();
        s.AppendLine("# 2. That each drive's top folder and the folder with the users are there, not what is in them.");
        s.AppendLine($"foreach ($folder in $seen) {{ [HpdEntries]::Set($folder, $capability, {WindowsAccess.SeeAttributesForGood}) }}");
        if (tools is { Count: > 0 })
        {
            s.AppendLine();
            s.AppendLine("# 3. Folders with tools, to read and to run.");
            foreach (string tool in tools)
            {
                string literal = Sessions.WindowsSessionAccountSetup.Q(Path.TrimEndingDirectorySeparator(tool.TrimEnd('\\')));
                s.AppendLine($"if (-not (Test-Path -LiteralPath {literal} -PathType Container)) {{ throw ('There is no folder ' + {literal}) }}");
                s.AppendLine($"if (-not [HpdEntries]::IsOpen({literal}, {(int)System.Security.AccessControl.FileSystemRights.ReadAndExecute}, $true)) {{");
                s.AppendLine($"  icacls.exe {literal} /grant \"*${{capability}}:(OI)(CI)(RX)\" /Q | Out-Null");
                s.AppendLine($"  if ($LASTEXITCODE -ne 0) {{ throw ('Could not open ' + {literal}) }}");
                s.AppendLine($"  if (-not ((Test-Path $read) -and ((Get-Content -Encoding UTF8 $read) -contains {literal}))) {{ Add-Content -Encoding UTF8 -Path $read -Value {literal} }}");
                s.AppendLine("}");
            }

            s.AppendLine();
            s.AppendLine("# 4. That the folders above them are there, which Node.js asks for each.");
            s.AppendLine("$opened = @(if (Test-Path $read) { Get-Content -Encoding UTF8 $read })");
            s.AppendLine($"foreach ($tool in $opened + @({string.Join(", ", tools.Select(static tool => Sessions.WindowsSessionAccountSetup.Q(tool.TrimEnd('\\'))))})) {{");
            s.AppendLine("  for ($folder = Split-Path -Parent $tool; $folder; $folder = Split-Path -Parent $folder) {");
            s.AppendLine("    if ($opened -contains $folder -or $seen -contains $folder -or -not (Test-Path -LiteralPath $folder)) { continue }");
            s.AppendLine($"    if ([HpdEntries]::IsOpen($folder, {WindowsAccess.SeeAttributes}, $false)) {{ continue }}");
            s.AppendLine($"    [HpdEntries]::Set($folder, $capability, {WindowsAccess.SeeAttributesForGood})");
            s.AppendLine("    if (-not ((Test-Path $above) -and ((Get-Content -Encoding UTF8 $above) -contains $folder))) { Add-Content -Encoding UTF8 -Path $above -Value $folder }");
            s.AppendLine("  }");
            s.AppendLine("}");
        }

        s.AppendLine();
        s.AppendLine("Write-Output 'HPD sandboxes can use developer tools on this machine.'");
        return s.ToString();
    }

    /// <summary>The script that takes back all that <see cref="Script"/> gave.</summary>
    public static string RemoveScript()
    {
        var s = new StringBuilder();
        s.AppendLine("# Takes back what HPD's sandboxes were given on this machine.");
        s.AppendLine(Common);
        s.AppendLine($"$capability = '{Capability}'");
        s.AppendLine(Entries);
        s.AppendLine($"Unregister-ScheduledTask -TaskPath '\\HPD\\' -TaskName '{TaskName}' -Confirm:$false -ErrorAction SilentlyContinue");
        s.AppendLine($"[HpdEntries]::Set('{WindowsAccess.NullDevice}', $capability, 0)");
        s.AppendLine($"[HpdEntries]::Set('{WindowsAccess.MountPoints}', $capability, 0)");
        s.AppendLine("foreach ($folder in $seen) { [HpdEntries]::Set($folder, $capability, 0) }");
        s.AppendLine("if (Test-Path $read) {");
        s.AppendLine("  foreach ($folder in Get-Content -Encoding UTF8 $read) {");
        s.AppendLine("    if (Test-Path -LiteralPath $folder) {");
        s.AppendLine("      icacls.exe $folder /remove:g \"*$capability\" /Q | Out-Null");
        s.AppendLine("      if ($LASTEXITCODE -ne 0) { throw \"Could not close $folder\" }");
        s.AppendLine("    }");
        s.AppendLine("  }");
        s.AppendLine("}");
        s.AppendLine("if (Test-Path $above) {");
        s.AppendLine("  foreach ($folder in Get-Content -Encoding UTF8 $above) { if (Test-Path -LiteralPath $folder) { [HpdEntries]::Set($folder, $capability, 0) } }");
        s.AppendLine("}");
        s.AppendLine("Remove-Item -Force -ErrorAction SilentlyContinue -Path $atStart, $read, $above");
        s.AppendLine("Write-Output 'Taken back.'");
        return s.ToString();
    }

    /// <summary>What sandboxes on this machine still cannot use, in words, or nothing when the machine is ready. Needs no administrator.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<string> Missing() => WindowsSandboxReadiness.Missing();
}
