namespace HPD.Environment.HostProcess;

using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.Windows;

/// <summary>
/// The programs of a unit on Windows. A folder stays where it is, and the unit's AppContainers are let read it. A file is copied into a folder
/// of its own, because Windows looks for programs in folders and everything beside it would come along.
/// </summary>
internal sealed class WindowsUnitPrograms
{
    public WindowsUnitPrograms(IReadOnlyList<SandboxProgram> programs)
    {
        var needed = new List<string>();
        var searched = new List<string>();
        foreach (var program in programs)
        {
            if (File.Exists(program.Path))
            {
                string folder = ProgramFiles.CopyOf(program.Path, program.Commands.Keys.Single());
                needed.Add(folder);
                searched.Add(folder);
                continue;
            }

            needed.Add(Path.GetFullPath(program.Path));
            searched.AddRange(program.Commands.Values.Select(static path => Path.GetDirectoryName(Path.GetFullPath(path))!));
        }

        Needed = needed.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Searched = searched.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>What the unit's processes must be able to read.</summary>
    public IReadOnlyList<string> Needed { get; }

    /// <summary>Where they look for programs first.</summary>
    public IReadOnlyList<string> Searched { get; }

    /// <summary>Whether our AppContainers can read a folder already, as those in Program Files or those an administrator opened (<see cref="WindowsSandboxSetup"/>). Its access need not and often cannot be changed.</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsOpen(string folder)
    {
        return new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Any(rule => (rule.IdentityReference.Equals(WindowsSandboxCapability.EveryAppContainer) || rule.IdentityReference.Equals(WindowsSandboxCapability.Sid)) && rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0);
    }
}
