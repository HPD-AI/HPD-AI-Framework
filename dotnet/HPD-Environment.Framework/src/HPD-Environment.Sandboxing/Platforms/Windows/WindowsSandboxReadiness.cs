namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.Versioning;

/// <summary>Whether an administrator has opened to our AppContainers what developer tools cannot do without.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsSandboxReadiness
{
    /// <summary>What is still closed, in words.</summary>
    public static IReadOnlyList<string> Missing()
    {
        var missing = new List<string>();
        if (!Has(WindowsAccess.NullDevice, WindowsAccess.ReadAndWrite))
            missing.Add("the null device (NUL), which git and Python open");
        if (!Has(WindowsAccess.MountPoints, WindowsAccess.SeeAttributes))
            missing.Add("the names of drives, by which git finds the folder it is in");
        string system = Path.GetPathRoot(System.Environment.SystemDirectory)!;
        string users = Path.GetDirectoryName(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)) ?? system;
        foreach (string folder in new[] { system, users }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Has(folder, WindowsAccess.SeeAttributes))
                missing.Add($"the attributes of {folder}, which Node.js reads");
        }

        return missing;
    }

    private static bool Has(string path, int access)
    {
        try { return WindowsObjectAccess.Has(path, access, WindowsSandboxCapability.Sid, WindowsSandboxCapability.EveryAppContainer); }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
