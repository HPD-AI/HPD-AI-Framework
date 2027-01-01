namespace HPD.Environment.Sandboxing.Platforms.Windows;

using System.Runtime.Versioning;

/// <summary>Whether an administrator has opened to our AppContainers what developer tools cannot do without.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsSandboxReadiness
{
    /// <summary>What an administrator runs once.</summary>
    public static string Command => $"{PackagedProgram.Command("hpd-session-launcher")} sandbox setup";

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
        // Those that the setup opens. A drive may have come since.
        var drives = DriveInfo.GetDrives().Where(static drive => drive is { DriveType: DriveType.Fixed, IsReady: true, DriveFormat: "NTFS" or "ReFS" })
            .Select(static drive => drive.Name);
        foreach (string folder in drives.Append(system).Append(users).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Has(folder, WindowsAccess.SeeAttributes))
                missing.Add($"the attributes of {folder}, which Node.js reads");
        }

        return missing;
    }

    /// <summary>
    /// What a command that failed can be told, when it failed as the tools do that need what is closed: null otherwise. An agent would look for the
    /// fault in the project, and cannot do anything about it itself.
    /// </summary>
    public static string? Explain(string said) =>
        new[] { "denied", "EPERM", "/dev/null" }.Any(word => said.Contains(word, StringComparison.OrdinalIgnoreCase)) && Missing() is { Count: > 0 } missing
            ? $"This sandbox cannot use {string.Join(", nor ", missing)}. That is no fault of the project, and nothing in the sandbox can change it. " +
                $"The user opens it once, in PowerShell as an administrator: {Command}"
            : null;

    private static bool Has(string path, int access)
    {
        try { return WindowsObjectAccess.Has(path, access, WindowsSandboxCapability.Sid, WindowsSandboxCapability.EveryAppContainer); }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
